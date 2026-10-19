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
    private readonly SqlitePanelStore _store;
    private readonly HostRegistry _registry;
    private readonly ManagedServiceManager _managedServices;
    private readonly PanelConfiguration _configuration;
    private PanelApiServer? _apiServer;
    private MainWindow? _mainWindow;
    private MainWindowViewModel? _mainViewModel;
    private PanelUpdateViewModel? _updates;
    private bool _isExiting;
    private readonly WindowsTrayNotifier _notifier = new();
    private readonly Avalonia.Threading.DispatcherTimer _notificationExpiry = new()
    {
        Interval = TimeSpan.FromSeconds(15),
    };

    public App()
    {
        _configuration = Program.ResumeConfiguration ?? Program.LoginConfiguration ?? PanelConfiguration.FromEnvironment();
        _store = new SqlitePanelStore(_configuration.DatabasePath, _configuration.RetentionDays);
        _registry = new HostRegistry(_store);
        _managedServices = new ManagedServiceManager(_store);
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _apiServer = new PanelApiServer(_registry, _configuration.ApiPort);
            var loginStartup = OperatingSystem.IsWindows()
                ? new WindowsLoginStartup(new CurrentUserLoginStartupEntry(), Environment.ProcessPath ?? "", _configuration)
                : null;
            _mainViewModel = new MainWindowViewModel(_registry, _managedServices, _configuration.ApiAddress, loginStartup: loginStartup);
            _updates = new PanelUpdateViewModel(_configuration, path => _store.CreateBackup(path),
                hidden => !_isExiting && (!hidden || _mainWindow is { IsVisible: false }) && !_mainViewModel.HasActiveOperations,
                () => { _isExiting = true; desktop.Shutdown(); });
            _mainViewModel.Updates = _updates;
            _ = StartApiAsync(_apiServer, _mainViewModel);
            _mainWindow = new MainWindow
            {
                DataContext = _mainViewModel,
            };
            _updates.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(PanelUpdateViewModel.IsInstalling))
                    _mainWindow.IsEnabled = !_updates.IsInstalling;
            };
            _mainViewModel.SetWindowVisible(false);
            _mainWindow.PropertyChanged += (_, args) =>
            {
                if (args.Property == Window.IsVisibleProperty)
                    _mainViewModel.SetWindowVisible(_mainWindow.IsVisible);
            };
            _mainWindow.Closing += (_, eventArgs) =>
            {
                if (_isExiting)
                    return;

                eventArgs.Cancel = true;
                _mainWindow.Hide();
            };
            // The desktop lifetime automatically shows MainWindow. Do not assign it on login.
            if (Program.LoginConfiguration is null && !Program.ResumeHidden)
                desktop.MainWindow = _mainWindow;
            _notificationExpiry.Tick += (_, _) =>
            {
                _notificationExpiry.Stop();
                _notifier.Dispose();
            };
            _managedServices.AttentionRequired += OnAttentionRequired;
            _managedServices.StartMonitoring();
            _updates.Start();
            desktop.Exit += (_, _) =>
            {
                _managedServices.AttentionRequired -= OnAttentionRequired;
                _notificationExpiry.Stop();
                _notifier.Dispose();
                _updates.Dispose();
                _mainViewModel.Dispose();
                _managedServices.Dispose();
                _apiServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                _store.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartApiAsync(PanelApiServer server, MainWindowViewModel viewModel)
    {
        try
        {
            await server.StartAsync();
            viewModel.SetApiState("API online", isHealthy: true);
            if (Program.LoginConfiguration is not null)
                await Task.Run(_managedServices.StartLoginServices);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"ServerPanel API failed to start: {exception}");
            viewModel.SetApiState("API startup failed", isHealthy: false);
            TryWriteStartupError(exception);
        }
    }

    private void TryWriteStartupError(Exception exception)
    {
        try
        {
            var directory = Path.GetDirectoryName(_configuration.DatabasePath)!;
            Directory.CreateDirectory(directory);
            var logPath = Path.Combine(directory, "serverpanel.log");
            File.AppendAllText(logPath, $"[{DateTimeOffset.UtcNow:O}] API startup failed{Environment.NewLine}{exception}{Environment.NewLine}");
        }
        catch (Exception logException)
        {
            System.Diagnostics.Trace.WriteLine($"ServerPanel could not write startup log: {logException}");
        }
    }

    private void TrayIconClicked(object? sender, EventArgs eventArgs) => ShowMainWindow();

    private void OnAttentionRequired(object? sender, string message) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!_isExiting)
            {
                _notifier.Show(_mainWindow?.TryGetPlatformHandle()?.Handle ?? 0, message);
                _notificationExpiry.Stop();
                _notificationExpiry.Start();
            }
        });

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

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = _mainWindow;

        if (!_mainWindow.IsVisible)
            _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;

        _mainWindow.Activate();
    }
}
