using System.Text;
using System.Text.Json;
using GameLauncher.Models;

namespace GameLauncher.Services;

public interface IConfigService
{
    /// <summary>Absolute path of the JSON config file.</summary>
    string ConfigPath { get; }

    /// <summary>Human-readable warning produced by the most recent <see cref="Load"/>, or null.</summary>
    string? LastLoadWarning { get; }

    LauncherConfig Load();

    void Save(LauncherConfig config);
}

/// <summary>
/// Reads and writes <see cref="LauncherConfig"/> as JSON under %LocalAppData%\GameLauncher\config.json.
/// </summary>
public sealed class ConfigService : IConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>%LocalAppData%\GameLauncher</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GameLauncher");

    public ConfigService(string? configPath = null)
    {
        ConfigPath = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(DefaultDirectory, "config.json")
            : Path.GetFullPath(configPath);
    }

    public string ConfigPath { get; }

    public string? LastLoadWarning { get; private set; }

    public LauncherConfig Load()
    {
        LastLoadWarning = null;

        if (!File.Exists(ConfigPath))
        {
            return new LauncherConfig();
        }

        try
        {
            string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
            LauncherConfig? loaded = JsonSerializer.Deserialize<LauncherConfig>(json, JsonOptions);
            return loaded is null ? new LauncherConfig() : Sanitize(loaded);
        }
        catch (JsonException ex)
        {
            string backupPath = ConfigPath + ".corrupt";
            try
            {
                File.Move(ConfigPath, backupPath, overwrite: true);
                LastLoadWarning = $"Config file was invalid ({ex.Message}). Defaults were loaded; the broken file was kept as {backupPath}.";
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                LastLoadWarning = $"Config file was invalid ({ex.Message}). Defaults were loaded.";
            }

            return new LauncherConfig();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LastLoadWarning = $"Config file could not be read ({ex.Message}). Defaults were loaded.";
            return new LauncherConfig();
        }
    }

    public void Save(LauncherConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        string? directory = Path.GetDirectoryName(ConfigPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(Sanitize(config), JsonOptions);
        string tempPath = ConfigPath + ".tmp";

        // Write to a temp file first so a crash mid-write never leaves a truncated config behind.
        File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (File.Exists(ConfigPath))
        {
            File.Replace(tempPath, ConfigPath, destinationBackupFileName: null);
        }
        else
        {
            File.Move(tempPath, ConfigPath);
        }
    }

    private static LauncherConfig Sanitize(LauncherConfig source) => new()
    {
        ExecutablePath = source.ExecutablePath?.Trim() ?? string.Empty,
        DisplayName = string.IsNullOrWhiteSpace(source.DisplayName)
            ? LauncherConfig.DefaultDisplayName
            : source.DisplayName.Trim(),
        CustomLaunchArgs = source.CustomLaunchArgs?.Trim() ?? string.Empty,
        LocalServerPort = source.LocalServerPort is >= 1 and <= 65535
            ? source.LocalServerPort
            : LauncherConfig.DefaultLocalServerPort,
        AutoStartLocalServer = source.AutoStartLocalServer
    };
}
