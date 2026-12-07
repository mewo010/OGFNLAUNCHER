using System.Windows;
using GameLauncher.Services;
using GameLauncher.ViewModels;

namespace GameLauncher;

/// <summary>
/// Composition root: builds the service graph, the main view model and the main window.
/// </summary>
public partial class App : Application
{
    private LocalApiService? _localApiService;
    private MainWindowViewModel? _mainWindowViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        var configService = new ConfigService();
        _localApiService = new LocalApiService();
        var gameProcessService = new GameProcessService(_localApiService);

        _mainWindowViewModel = new MainWindowViewModel(
            configService,
            gameProcessService,
            Views.MainWindow.PickExecutable,
            Views.MainWindow.PickFolder);

        var window = new Views.MainWindow(_mainWindowViewModel);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // Saves settings, stops the game and releases the mock API port.
            _mainWindowViewModel?.Dispose();
        }
        finally
        {
            // Idempotent safety net so the listener can never outlive the app.
            _localApiService?.Dispose();
        }

        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;

        MessageBox.Show(
            $"An unexpected error occurred and the launcher will close.\n\n{e.Exception.Message}",
            "UE4 Dev Launcher",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        Shutdown(1);
    }
}
