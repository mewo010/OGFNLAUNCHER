using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using GameLauncher.ViewModels;
using Microsoft.Win32;

namespace GameLauncher.Views;

/// <summary>
/// View-only code: dialogs, console auto-scroll and window chrome. No business logic lives here.
/// </summary>
public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;

    private readonly MainWindowViewModel _viewModel;
    private bool _autoScroll = true;

    public MainWindow(MainWindowViewModel viewModel)
    {
        InitializeComponent();

        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = _viewModel;
        Closing += OnClosing;
    }

    /// <summary>Shows an "open file" dialog for .exe files. Returns null when cancelled.</summary>
    public static string? PickExecutable(string? initialDirectory)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select the game executable",
            Filter = "Executables (*.exe)|*.exe",
            CheckFileExists = true,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        Window? owner = Application.Current?.MainWindow;
        bool? accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return accepted == true ? dialog.FileName : null;
    }

    /// <summary>Shows a folder picker. Returns null when cancelled.</summary>
    public static string? PickFolder(string? initialDirectory)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the game install folder",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        Window? owner = Application.Current?.MainWindow;
        bool? accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        return accepted == true ? dialog.FolderName : null;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        EnableDarkTitleBar();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_viewModel.IsGameRunning)
        {
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            this,
            "The game is still running. Closing the launcher will stop it and shut down the local API server.\n\nClose anyway?",
            "UE4 Dev Launcher",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (result != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
    }

    /// <summary>Keeps the console pinned to the newest line unless the user has scrolled up.</summary>
    private void LogScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0)
        {
            _autoScroll = LogScrollViewer.VerticalOffset >= LogScrollViewer.ScrollableHeight - 1.0;
        }
        else if (_autoScroll)
        {
            LogScrollViewer.ScrollToEnd();
        }
    }

    private void EnableDarkTitleBar()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        int enabled = 1;
        if (DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int)) != 0)
        {
            // Windows 10 builds before 20H1 used attribute 19. Failure here only means a light title bar.
            _ = DwmSetWindowAttribute(handle, DwmwaUseImmersiveDarkModeLegacy, ref enabled, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
