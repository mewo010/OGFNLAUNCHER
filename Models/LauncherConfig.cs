namespace GameLauncher.Models;

/// <summary>
/// Persisted launcher settings. Serialized to %LocalAppData%\GameLauncher\config.json.
/// </summary>
public sealed class LauncherConfig
{
    public const int DefaultLocalServerPort = 8080;
    public const string DefaultDisplayName = "Player";

    /// <summary>Full path to the game's .exe.</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>Player display name, exposed to the game via the mock /profile route and environment variable.</summary>
    public string DisplayName { get; set; } = DefaultDisplayName;

    /// <summary>Raw command-line arguments passed to the game (for example: -windowed -ResX=1280 -log).</summary>
    public string CustomLaunchArgs { get; set; } = string.Empty;

    /// <summary>TCP port for the local mock API on 127.0.0.1.</summary>
    public int LocalServerPort { get; set; } = DefaultLocalServerPort;

    /// <summary>When true, the mock API is started before the game and stopped when the game exits.</summary>
    public bool AutoStartLocalServer { get; set; } = true;
}
