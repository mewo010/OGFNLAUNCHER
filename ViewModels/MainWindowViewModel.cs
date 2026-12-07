using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using GameLauncher.Models;
using GameLauncher.Services;

namespace GameLauncher.ViewModels;

/// <summary>Base class providing INotifyPropertyChanged plumbing.</summary>
public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

/// <summary>Synchronous ICommand backed by delegates.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action _execute;
    private readonly Func<bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke() ?? true;

    public void Execute(object? parameter) => _execute();

    public void RaiseCanExecuteChanged() => CommandManager.InvalidateRequerySuggested();
}

/// <summary>Asynchronous ICommand that blocks re-entry while running and reports exceptions to a callback.</summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private readonly Action<Exception> _onError;
    private bool _isExecuting;

    public AsyncRelayCommand(Func<Task> execute, Action<Exception> onError, Func<bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _onError = onError ?? throw new ArgumentNullException(nameof(onError));
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => !_isExecuting && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _isExecuting = true;
        RaiseCanExecuteChanged();

        try
        {
            await _execute();
        }
        catch (Exception ex)
        {
            _onError(ex);
        }
        finally
        {
            _isExecuting = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CommandManager.InvalidateRequerySuggested();
}

/// <summary>
/// Presentation logic for the launcher window. File and folder dialogs are injected as delegates
/// so this class never touches views and stays unit-testable.
/// </summary>
public sealed class MainWindowViewModel : ViewModelBase, IDisposable
{
    private const int MaxLogEntries = 2000;

    private readonly IConfigService _configService;
    private readonly IGameProcessService _gameProcessService;
    private readonly Func<string?, string?> _pickExecutable;
    private readonly Func<string?, string?> _pickFolder;
    private readonly Dispatcher _dispatcher;

    private string _executablePath;
    private string _displayName;
    private string _customLaunchArgs;
    private int _localServerPort;
    private bool _autoStartLocalServer;
    private bool _isGameRunning;
    private string _statusText = "Ready";
    private bool _disposed;

    /// <param name="pickExecutable">Shows a file picker; receives an initial directory, returns the chosen .exe or null.</param>
    /// <param name="pickFolder">Shows a folder picker; receives an initial directory, returns the chosen folder or null.</param>
    public MainWindowViewModel(
        IConfigService configService,
        IGameProcessService gameProcessService,
        Func<string?, string?> pickExecutable,
        Func<string?, string?> pickFolder)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _gameProcessService = gameProcessService ?? throw new ArgumentNullException(nameof(gameProcessService));
        _pickExecutable = pickExecutable ?? throw new ArgumentNullException(nameof(pickExecutable));
        _pickFolder = pickFolder ?? throw new ArgumentNullException(nameof(pickFolder));
        _dispatcher = Dispatcher.CurrentDispatcher;

        LauncherConfig config = _configService.Load();
        _executablePath = config.ExecutablePath;
        _displayName = config.DisplayName;
        _customLaunchArgs = config.CustomLaunchArgs;
        _localServerPort = config.LocalServerPort;
        _autoStartLocalServer = config.AutoStartLocalServer;

        LogEntries = new ObservableCollection<string>();

        BrowseExecutableCommand = new RelayCommand(BrowseExecutable);
        BrowseFolderCommand = new AsyncRelayCommand(BrowseFolderAsync, OnCommandError);
        LaunchCommand = new RelayCommand(Launch, () => !IsGameRunning && !string.IsNullOrWhiteSpace(ExecutablePath));
        StopCommand = new AsyncRelayCommand(StopAsync, OnCommandError, () => IsGameRunning);
        ClearLogCommand = new RelayCommand(() => LogEntries.Clear(), () => LogEntries.Count > 0);
        CopyLogCommand = new RelayCommand(CopyLog, () => LogEntries.Count > 0);

        _gameProcessService.LogMessage += OnServiceLog;
        _gameProcessService.ProcessExited += OnProcessExited;

        AppendLog("UE4 Dev Launcher ready.");
        AppendLog($"Config: {_configService.ConfigPath}");
        if (_configService.LastLoadWarning is { } warning)
        {
            AppendLog($"Warning: {warning}");
        }
    }

    public ObservableCollection<string> LogEntries { get; }

    public ICommand BrowseExecutableCommand { get; }

    public ICommand BrowseFolderCommand { get; }

    public ICommand LaunchCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand ClearLogCommand { get; }

    public ICommand CopyLogCommand { get; }

    public string ExecutablePath
    {
        get => _executablePath;
        set
        {
            if (SetProperty(ref _executablePath, value ?? string.Empty))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value ?? string.Empty);
    }

    public string CustomLaunchArgs
    {
        get => _customLaunchArgs;
        set => SetProperty(ref _customLaunchArgs, value ?? string.Empty);
    }

    public int LocalServerPort
    {
        get => _localServerPort;
        set => SetProperty(ref _localServerPort, value);
    }

    public bool AutoStartLocalServer
    {
        get => _autoStartLocalServer;
        set => SetProperty(ref _autoStartLocalServer, value);
    }

    public bool IsGameRunning
    {
        get => _isGameRunning;
        private set
        {
            if (SetProperty(ref _isGameRunning, value))
            {
                OnPropertyChanged(nameof(CanEditSettings));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    /// <summary>Settings are read-only while a game is running.</summary>
    public bool CanEditSettings => !_isGameRunning;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    /// <summary>Persists the current settings. Called on launch and when the app closes.</summary>
    public void SaveConfig() => _configService.Save(BuildConfig());

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _gameProcessService.LogMessage -= OnServiceLog;
        _gameProcessService.ProcessExited -= OnProcessExited;

        try
        {
            _configService.Save(BuildConfig());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Shutting down: a failed save must not block releasing the game process and the API port.
        }

        _gameProcessService.Dispose();
    }

    private LauncherConfig BuildConfig() => new()
    {
        ExecutablePath = ExecutablePath.Trim().Trim('"'),
        DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? LauncherConfig.DefaultDisplayName : DisplayName.Trim(),
        CustomLaunchArgs = CustomLaunchArgs.Trim(),
        LocalServerPort = LocalServerPort,
        AutoStartLocalServer = AutoStartLocalServer
    };

    private void BrowseExecutable()
    {
        string? selected = _pickExecutable(GetInitialDirectory());
        if (!string.IsNullOrWhiteSpace(selected))
        {
            ExecutablePath = selected;
            AppendLog($"Selected executable: {selected}");
        }
    }

    private async Task BrowseFolderAsync()
    {
        string? folder = _pickFolder(GetInitialDirectory());
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        AppendLog($"Scanning {folder} for executables...");
        IReadOnlyList<string> candidates = await Task.Run(() => _gameProcessService.DiscoverExecutables(folder));

        if (candidates.Count == 1)
        {
            ExecutablePath = candidates[0];
            AppendLog($"Selected executable: {candidates[0]}");
            return;
        }

        AppendLog(candidates.Count == 0
            ? "No executables found in that folder. Pick one manually."
            : $"Found {candidates.Count} executables in that folder. Pick the one to launch.");

        string? selected = _pickExecutable(folder);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            ExecutablePath = selected;
            AppendLog($"Selected executable: {selected}");
        }
    }

    private void Launch()
    {
        if (AutoStartLocalServer && LocalServerPort is < 1 or > 65535)
        {
            AppendLog("Launch aborted: the local API port must be between 1 and 65535.");
            StatusText = "Invalid port";
            return;
        }

        LauncherConfig config = BuildConfig();

        try
        {
            _configService.Save(config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLog($"Warning: could not save config: {ex.Message}");
        }

        try
        {
            int processId = _gameProcessService.Launch(config);
            IsGameRunning = true;
            StatusText = $"Running (PID {processId})";
        }
        catch (Exception ex)
        {
            AppendLog($"Launch failed: {ex.Message}");
            StatusText = "Launch failed";
        }
    }

    private async Task StopAsync()
    {
        StatusText = "Stopping...";
        await _gameProcessService.StopAsync();

        // If nothing was actually running, make sure the UI does not stay stuck in the running state.
        if (!_gameProcessService.IsRunning && IsGameRunning)
        {
            IsGameRunning = false;
            StatusText = "Ready";
        }
    }

    private void CopyLog()
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, LogEntries));
        }
        catch (ExternalException ex)
        {
            AppendLog($"Could not copy to the clipboard: {ex.Message}");
        }
    }

    private void OnServiceLog(string message) => AppendLog(message);

    private void OnProcessExited(int exitCode)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            IsGameRunning = false;
            StatusText = $"Game exited (code {exitCode})";
        });
    }

    private void OnCommandError(Exception exception) => AppendLog($"Unexpected error: {exception.Message}");

    private string? GetInitialDirectory()
    {
        try
        {
            string? directory = Path.GetDirectoryName(ExecutablePath.Trim().Trim('"'));
            return !string.IsNullOrEmpty(directory) && Directory.Exists(directory) ? directory : null;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Thread-safe: may be called from any thread; the collection is only touched on the UI thread.</summary>
    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";

        if (_dispatcher.CheckAccess())
        {
            AddLogLine(line);
        }
        else
        {
            _dispatcher.InvokeAsync(() => AddLogLine(line));
        }
    }

    private void AddLogLine(string line)
    {
        if (_disposed)
        {
            return;
        }

        LogEntries.Add(line);
        while (LogEntries.Count > MaxLogEntries)
        {
            LogEntries.RemoveAt(0);
        }
    }
}
