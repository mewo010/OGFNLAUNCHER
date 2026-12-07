using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using GameLauncher.Models;

namespace GameLauncher.Services;

/// <summary>A canned HTTP response: status code plus a JSON body.</summary>
public readonly record struct MockResponse(int StatusCode, string Json);

public interface ILocalApiService : IDisposable
{
    /// <summary>True while the HTTP listener is accepting requests.</summary>
    bool IsRunning { get; }

    /// <summary>Base URL (for example http://127.0.0.1:8080) while running, otherwise null.</summary>
    string? BaseUrl { get; }

    /// <summary>Raised from background threads with human-readable log lines.</summary>
    event Action<string>? LogMessage;

    /// <summary>Adds or replaces a route that is answered by a handler.</summary>
    void RegisterRoute(string path, Func<HttpListenerRequest, MockResponse> handler);

    /// <summary>Adds or replaces a route that always returns the same JSON body.</summary>
    void RegisterStaticRoute(string path, string json, int statusCode = 200);

    /// <summary>Removes a route. Returns false if it was not registered.</summary>
    bool RemoveRoute(string path);

    /// <summary>Starts listening on http://127.0.0.1:{port}/. Throws if already running or the port is unavailable.</summary>
    void Start(int port, string displayName);

    /// <summary>Stops listening and releases the port. Safe to call repeatedly.</summary>
    void Stop();
}

/// <summary>
/// Lightweight localhost mock HTTP server built on <see cref="HttpListener"/>.
/// Routes resolve in this order: JSON overrides file (mock-routes.json), registered routes, 404.
/// </summary>
public sealed class LocalApiService : ILocalApiService
{
    public const string OverridesFileName = "mock-routes.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Func<HttpListenerRequest, MockResponse>> _routes =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly object _lifecycleLock = new();
    private readonly string _overridesPath;

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private string? _baseUrl;
    private bool _disposed;

    private volatile string _displayName = LauncherConfig.DefaultDisplayName;
    private volatile IReadOnlyDictionary<string, MockResponse> _fileOverrides =
        new Dictionary<string, MockResponse>();

    public LocalApiService(string? overridesPath = null)
    {
        _overridesPath = string.IsNullOrWhiteSpace(overridesPath)
            ? Path.Combine(ConfigService.DefaultDirectory, OverridesFileName)
            : Path.GetFullPath(overridesPath);

        RegisterDefaultRoutes();
    }

    public event Action<string>? LogMessage;

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _listener?.IsListening == true;
            }
        }
    }

    public string? BaseUrl
    {
        get
        {
            lock (_lifecycleLock)
            {
                return _baseUrl;
            }
        }
    }

    public void RegisterRoute(string path, Func<HttpListenerRequest, MockResponse> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(handler);
        _routes[NormalizePath(path)] = handler;
    }

    public void RegisterStaticRoute(string path, string json, int statusCode = 200)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(json);

        if (statusCode is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "Status code must be between 100 and 599.");
        }

        // Fail fast on malformed JSON instead of serving it to the game later.
        using (JsonDocument.Parse(json))
        {
        }

        var response = new MockResponse(statusCode, json);
        RegisterRoute(path, _ => response);
    }

    public bool RemoveRoute(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return _routes.TryRemove(NormalizePath(path), out _);
    }

    public void Start(int port, string displayName)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        }

        string prefix = $"http://127.0.0.1:{port}/";

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_listener is not null)
            {
                throw new InvalidOperationException("The local API server is already running.");
            }

            _displayName = string.IsNullOrWhiteSpace(displayName) ? LauncherConfig.DefaultDisplayName : displayName.Trim();
            _fileOverrides = LoadFileOverrides();

            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);

            try
            {
                listener.Start();
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                throw new InvalidOperationException(
                    $"Could not start the local API server on {prefix} ({ex.Message}). The port may already be in use.", ex);
            }

            var cts = new CancellationTokenSource();
            _listener = listener;
            _cts = cts;
            _baseUrl = prefix.TrimEnd('/');
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        }

        Log($"Local API listening on {prefix}");
    }

    public void Stop()
    {
        HttpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;

        lock (_lifecycleLock)
        {
            listener = _listener;
            cts = _cts;
            acceptLoop = _acceptLoop;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
            _baseUrl = null;
        }

        if (listener is null)
        {
            return;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already cancelled and disposed; nothing to do.
        }

        try
        {
            listener.Stop();
        }
        catch (ObjectDisposedException)
        {
            // Listener was already closed.
        }

        // Close releases the port binding.
        listener.Close();

        try
        {
            acceptLoop?.Wait(ShutdownTimeout);
        }
        catch (AggregateException)
        {
            // The accept loop ends with an expected exception when the listener closes.
        }

        cts?.Dispose();
        Log("Local API stopped.");
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private void RegisterDefaultRoutes()
    {
        RegisterRoute("/health", _ => Json(200, new
        {
            status = "ok",
            service = "UE4 Dev Launcher Local API",
            timestampUtc = DateTime.UtcNow
        }));

        RegisterRoute("/auth/token", _ => Json(200, new
        {
            access_token = $"local-dev-{Guid.NewGuid():N}",
            token_type = "Bearer",
            expires_in = 3600,
            scope = "local"
        }));

        RegisterRoute("/profile", _ => Json(200, new
        {
            id = "local-player-0001",
            displayName = _displayName,
            level = 1,
            offline = true
        }));
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;

            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                break;
            }
            catch (HttpListenerException ex)
            {
                if (token.IsCancellationRequested || !listener.IsListening)
                {
                    break;
                }

                // A single bad connection (for example a reset) must not take the server down.
                Log($"Local API accept error: {ex.Message}");
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleRequestAsync(context), CancellationToken.None);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;
        string path = NormalizePath(request.Url?.AbsolutePath ?? "/");

        MockResponse result;
        try
        {
            result = Resolve(request, path);
        }
        catch (Exception ex)
        {
            Log($"Local API handler for {path} failed: {ex.Message}");
            result = Json(500, new { error = "handler_failed", message = ex.Message });
        }

        Log($"{request.HttpMethod} {path} -> {result.StatusCode}");

        try
        {
            byte[] payload = Encoding.UTF8.GetBytes(result.Json);
            response.StatusCode = result.StatusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers.Set("Cache-Control", "no-store");
            response.ContentLength64 = payload.Length;

            if (!string.Equals(request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                await response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or IOException)
        {
            Log($"Local API could not write response for {path}: {ex.Message}");
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // Client disconnected or listener already closed.
            }
        }
    }

    private MockResponse Resolve(HttpListenerRequest request, string path)
    {
        if (_fileOverrides.TryGetValue(path, out MockResponse fileResponse))
        {
            return fileResponse;
        }

        if (_routes.TryGetValue(path, out Func<HttpListenerRequest, MockResponse>? handler))
        {
            return handler(request);
        }

        return Json(404, new { error = "not_found", path });
    }

    /// <summary>
    /// Reads mock-routes.json: { "/path": { "status": 200, "body": { ... } }, ... }.
    /// Missing file is normal; malformed entries are skipped with a log line.
    /// </summary>
    private Dictionary<string, MockResponse> LoadFileOverrides()
    {
        var overrides = new Dictionary<string, MockResponse>(StringComparer.OrdinalIgnoreCase);

        if (!File.Exists(_overridesPath))
        {
            return overrides;
        }

        try
        {
            var options = new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            };

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(_overridesPath, Encoding.UTF8), options);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                Log($"Ignoring {OverridesFileName}: the root must be a JSON object.");
                return overrides;
            }

            foreach (JsonProperty entry in document.RootElement.EnumerateObject())
            {
                JsonElement spec = entry.Value;

                if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("body", out JsonElement body))
                {
                    Log($"Skipping override '{entry.Name}': expected an object with a \"body\" property.");
                    continue;
                }

                int status = 200;
                if (spec.TryGetProperty("status", out JsonElement statusElement))
                {
                    if (!statusElement.TryGetInt32(out status) || status is < 100 or > 599)
                    {
                        Log($"Skipping override '{entry.Name}': \"status\" must be an integer between 100 and 599.");
                        continue;
                    }
                }

                overrides[NormalizePath(entry.Name)] = new MockResponse(status, body.GetRawText());
            }

            Log($"Loaded {overrides.Count} route override(s) from {_overridesPath}");
        }
        catch (JsonException ex)
        {
            Log($"Ignoring {OverridesFileName}: invalid JSON ({ex.Message}).");
            overrides.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not read {OverridesFileName}: {ex.Message}");
            overrides.Clear();
        }

        return overrides;
    }

    private static MockResponse Json(int statusCode, object payload) =>
        new(statusCode, JsonSerializer.Serialize(payload, JsonOptions));

    private static string NormalizePath(string path)
    {
        string trimmed = path.Trim();

        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        trimmed = trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    private void Log(string message) => LogMessage?.Invoke(message);
}
