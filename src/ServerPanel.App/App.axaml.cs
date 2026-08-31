using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using ServerPanel.App.ViewModels;
using ServerPanel.App.Views;
using ServerPanel.App.Services;

namespace ServerPanel.App;

public partial class App : Application
{
    private readonly HostRegistry _registry = new();
    private PanelApiServer? _apiServer;
    private MainWindow? _mainWindow;
    private MainWindowViewModel? _mainViewModel;
    private bool _isExiting;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _apiServer = new PanelApiServer(_registry);
            _ = StartApiAsync(_apiServer);
            _mainViewModel = new MainWindowViewModel(_registry);
            _mainWindow = new MainWindow
            {
                DataContext = _mainViewModel,
            };
            _mainWindow.Closing += (_, eventArgs) =>
            {
                if (_isExiting)
                    return;

                eventArgs.Cancel = true;
                _mainWindow.Hide();
            };
            desktop.MainWindow = _mainWindow;
            desktop.Exit += (_, _) =>
            {
                _mainViewModel.Dispose();
                _apiServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task StartApiAsync(PanelApiServer server)
    {
        try { await server.StartAsync(); }
        catch (Exception exception) { System.Diagnostics.Trace.WriteLine($"ServerPanel API failed to start: {exception}"); }
    }

    private void TrayIconClicked(object? sender, EventArgs eventArgs) => ShowMainWindow();

    private void OpenMenuItemClicked(object? sender, EventArgs eventArgs) => ShowMainWindow();

    private void ExitMenuItemClicked(object? sender, EventArgs eventArgs)
    {
        _isExiting = true;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
            return;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;

        _mainWindow.Activate();
    }
}
