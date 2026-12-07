using System.ComponentModel;
using System.Diagnostics;
using GameLauncher.Models;

namespace GameLauncher.Services;

public interface IGameProcessService : IDisposable
{
    /// <summary>True while a launched game process is alive.</summary>
    bool IsRunning { get; }

    /// <summary>Raised from background threads with human-readable log lines (launcher, mock API and game output).</summary>
    event Action<string>? LogMessage;

    /// <summary>Raised from a background thread with the exit code after the game process ends.</summary>
    event Action<int>? ProcessExited;

    /// <summary>Validates the config, starts the mock API if enabled, launches the game and returns its process id.</summary>
    int Launch(LauncherConfig config);

    /// <summary>Asks the game to close, then terminates its process tree if it does not exit in time.</summary>
    Task StopAsync();

    /// <summary>Finds likely game executables below a folder, shallowest first.</summary>
    IReadOnlyList<string> DiscoverExecutables(string directory);
}

/// <summary>
/// Owns the lifetime of the launched game process and, when enabled, the local mock API for that session.
/// Disposing this service stops the game and the mock API and releases the listener port.
/// </summary>
public sealed class GameProcessService : IGameProcessService
{
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ForcedStopTimeout = TimeSpan.FromSeconds(5);

    private static readonly string[] ExcludedNameFragments =
    {
        "crashreport", "unins", "vcredist", "dxsetup", "prereq", "cefsubprocess", "unrealversionselector"
    };

    private static readonly string[] ExcludedPathFragments =
    {
        @"\Engine\Extras\", @"\Engine\Binaries\ThirdParty\", @"\Redist\"
    };

    private readonly ILocalApiService _localApi;
    private readonly object _sync = new();

    private Process? _process;
    private TaskCompletionSource<int>? _exitSource;
    private bool _ownsLocalApi;
    private bool _disposed;

    public GameProcessService(ILocalApiService localApi)
    {
        _localApi = localApi ?? throw new ArgumentNullException(nameof(localApi));
        _localApi.LogMessage += Log;
    }

    public event Action<string>? LogMessage;

    public event Action<int>? ProcessExited;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _process is not null;
            }
        }
    }

    public int Launch(LauncherConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string executable = ValidateExecutable(config.ExecutablePath);

        lock (_sync)
        {
            if (_process is not null)
            {
                throw new InvalidOperationException("A game process is already running. Stop it before launching again.");
            }
        }

        bool startedLocalApi = false;
        if (config.AutoStartLocalServer && !_localApi.IsRunning)
        {
            _localApi.Start(config.LocalServerPort, config.DisplayName);
            startedLocalApi = true;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            Arguments = config.CustomLaunchArgs?.Trim() ?? string.Empty,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        startInfo.Environment["LAUNCHER_DISPLAY_NAME"] = config.DisplayName ?? LauncherConfig.DefaultDisplayName;
        if (_localApi.IsRunning && _localApi.BaseUrl is { } baseUrl)
        {
            startInfo.Environment["LAUNCHER_API_URL"] = baseUrl;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                Log($"[game] {e.Data}");
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                Log($"[game:err] {e.Data}");
            }
        };
        process.Exited += OnProcessExited;

        var exitSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            // Publish the process before Start so the Exited handler can always find it.
            lock (_sync)
            {
                _process = process;
                _exitSource = exitSource;
                _ownsLocalApi = startedLocalApi;
            }

            if (!process.Start())
            {
                throw new InvalidOperationException("The operating system did not start the process.");
            }
        }
        catch
        {
            lock (_sync)
            {
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _exitSource = null;
                    _ownsLocalApi = false;
                }
            }

            process.Dispose();

            if (startedLocalApi)
            {
                _localApi.Stop();
            }

            throw;
        }

        int processId = -1;
        try
        {
            processId = process.Id;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (InvalidOperationException)
        {
            // The game exited immediately and was already cleaned up by the Exited handler.
        }

        Log($"Launched {Path.GetFileName(executable)} (PID {processId})"
            + (string.IsNullOrWhiteSpace(startInfo.Arguments) ? string.Empty : $" with arguments: {startInfo.Arguments}"));

        return processId;
    }

    public async Task StopAsync()
    {
        Process? process;
        TaskCompletionSource<int>? exitSource;

        lock (_sync)
        {
            process = _process;
            exitSource = _exitSource;
        }

        if (process is null || exitSource is null)
        {
            return;
        }

        Log("Stopping game process...");

        try
        {
            if (!process.HasExited)
            {
                // Windowed games react to a close request; headless ones return false and are terminated directly.
                if (process.CloseMainWindow())
                {
                    Task finished = await Task.WhenAny(exitSource.Task, Task.Delay(GracefulStopTimeout)).ConfigureAwait(false);
                    if (finished == exitSource.Task)
                    {
                        return;
                    }
                }

                Log("Game did not close gracefully; terminating the process tree.");
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited or was disposed by the Exited handler.
        }
        catch (Win32Exception ex)
        {
            Log($"Could not terminate the game process: {ex.Message}");
        }

        await Task.WhenAny(exitSource.Task, Task.Delay(ForcedStopTimeout)).ConfigureAwait(false);
    }

    public IReadOnlyList<string> DiscoverExecutables(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return Array.Empty<string>();
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 4,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };

        try
        {
            return Directory.EnumerateFiles(directory, "*.exe", options)
                .Where(path => !IsExcludedExecutable(path))
                .OrderBy(path => path.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"Could not scan {directory}: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        Process? process;
        lock (_sync)
        {
            process = _process;
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Already gone.
            }
        }

        _localApi.LogMessage -= Log;
        _localApi.Dispose();
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        if (sender is not Process process)
        {
            return;
        }

        int exitCode = -1;
        try
        {
            // Parameterless WaitForExit flushes the redirected output streams before we read the exit code.
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Exit code unavailable; keep -1.
        }

        TaskCompletionSource<int>? exitSource = null;
        bool stopLocalApi = false;

        lock (_sync)
        {
            if (ReferenceEquals(_process, process))
            {
                exitSource = _exitSource;
                stopLocalApi = _ownsLocalApi;
                _process = null;
                _exitSource = null;
                _ownsLocalApi = false;
            }
        }

        process.Dispose();

        if (stopLocalApi)
        {
            _localApi.Stop();
        }

        Log($"Game process exited with code {exitCode}.");
        ProcessExited?.Invoke(exitCode);
        exitSource?.TrySetResult(exitCode);
    }

    private static string ValidateExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("No game executable has been selected.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"The executable path is not valid: {ex.Message}", ex);
        }

        if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The selected file is not an .exe.");
        }

        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Executable not found: {fullPath}", fullPath);
        }

        return fullPath;
    }

    private static bool IsExcludedExecutable(string path)
    {
        string name = Path.GetFileName(path);
        foreach (string fragment in ExcludedNameFragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string fragment in ExcludedPathFragments)
        {
            if (path.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void Log(string message) => LogMessage?.Invoke(message);
}
