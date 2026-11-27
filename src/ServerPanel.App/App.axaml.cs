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
    private PanelRelayController? _relay;
    private PanelControlService? _control;
    private ServerPanel.Security.AccountAuthority? _accounts;
    private Avalonia.Threading.DispatcherTimer? _relayStatusTimer;
    private MainWindow? _mainWindow;
    private MainWindowViewModel? _mainViewModel;
    private PanelUpdateViewModel? _updates;
    private bool _isExiting;
    private bool _exitQueued;
    private bool _allowLifetimeShutdown;
    private bool _uiQuiesced;
    private bool _trayDisposed;
    private Task _apiStartup = Task.CompletedTask;
    private Task? _cleanupTask;
    private readonly object _cleanupGate = new();
    private PanelShutdownCoordinator? _shutdown;
    private TrayWindowController? _trayWindow;
    private readonly WindowsTrayNotifier _notifier = new();
    private readonly Avalonia.Threading.DispatcherTimer _notificationExpiry = new()
    {
        Interval = TimeSpan.FromSeconds(15),
    };

    public App()
    {
        _configuration = Program.ResumeConfiguration ?? Program.LoginConfiguration ?? PanelConfiguration.FromEnvironment();
        RemoteAccessSettings.ApplySaved(_configuration.DatabasePath);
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
            var ownerKey = Environment.GetEnvironmentVariable("SERVERPANEL_ACCOUNTS_OWNER_KEY");
            if (ownerKey is null && File.Exists(Path.Combine(_configuration.DatabasePath + ".security", "accounts.db")))
                throw new InvalidOperationException("This installation uses accounts. Restore its owner-key configuration; refusing to fall back to legacy authentication.");
            if (ownerKey is not null)
            {
                if (!Guid.TryParse(Environment.GetEnvironmentVariable("SERVERPANEL_INSTANCE_ID"), out var accountInstance) || accountInstance == Guid.Empty)
                    throw new InvalidOperationException("Stable installation UUID required for accounts.");
                var accountSettings = RemoteAccessSettings.FromEnvironment();
                _accounts = new(Path.Combine(_configuration.DatabasePath + ".security", "accounts.db"), accountInstance, ownerKey,
                    accountSettings.SessionMinutes, accountSettings.InvitationHours);
            }
            if (_accounts is not null || Environment.GetEnvironmentVariable("SERVERPANEL_CONTROL_TOKEN") is not null)
            {
                if (_accounts is null) _ = new ServerPanel.Connection.BearerKey(Environment.GetEnvironmentVariable("SERVERPANEL_CONTROL_TOKEN")!);
                if (!Guid.TryParse(Environment.GetEnvironmentVariable("SERVERPANEL_INSTANCE_ID"), out var instanceId) || instanceId == Guid.Empty)
                    throw new InvalidOperationException("A stable installation UUID is required for remote control.");
                var journalPath = _accounts is null ? _configuration.DatabasePath + ".control.db" : Path.Combine(_configuration.DatabasePath + ".security", "control.db");
                if (_accounts is not null && !File.Exists(journalPath) && File.Exists(_configuration.DatabasePath + ".control.db"))
                {
                    var stagingJournal = journalPath + ".copy-" + Guid.NewGuid().ToString("N");
                    using var original = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = _configuration.DatabasePath + ".control.db", Pooling = false }.ToString());
                    original.Open();
                    using (var target = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = stagingJournal, Pooling = false }.ToString()))
                    { target.Open(); original.BackupDatabase(target); }
                    File.Move(stagingJournal, journalPath);
                }
                _control = new(new ServerPanel.RemoteControl.ControlJournal(journalPath, instanceId),
                    request => _managedServices.ExecuteRemoteControl(request, _accounts is null ? null : () => _accounts.VerifyControl(request)), _registry,
                    _accounts is null ? null : _accounts.VerifyControl, _accounts is null ? null : _accounts.Confirm, _accounts is null ? null : _accounts.AuditCommand);
            }
            _apiServer = new PanelApiServer(_registry, _configuration.ApiPort,
                PanelRemoteOptions.FromEnvironment(), _managedServices, _control, _accounts);
            _relay = PanelRelayController.FromEnvironment(_registry, _managedServices, _control, _accounts);
            _relay?.Start();
            var loginStartup = OperatingSystem.IsWindows()
                ? new WindowsLoginStartup(new CurrentUserLoginStartupEntry(), Environment.ProcessPath ?? "", _configuration)
                : null;
            _mainViewModel = new MainWindowViewModel(_registry, _managedServices, _configuration.ApiAddress, loginStartup: loginStartup);
            _mainViewModel.Security = new SecuritySettingsViewModel(_configuration.DatabasePath, _accounts);
            if (_relay is not null)
            {
                _mainViewModel.RelayStatus = "Relay connecting";
                _relayStatusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
                _relayStatusTimer.Tick += (_, _) => _mainViewModel.RelayStatus = "Relay: " + string.Join(" / ", _relay.States);
                _relayStatusTimer.Start();
            }
            _updates = new PanelUpdateViewModel(_configuration, path => _store.CreateBackup(path),
                hidden => !_isExiting && (!hidden || _mainWindow is { IsVisible: false }) && !_mainViewModel.HasActiveOperations,
                () => QueueExit(desktop));
            _mainViewModel.Updates = _updates;
            _apiStartup = StartApiAsync(_apiServer, _mainViewModel);
            _mainWindow = new MainWindow
            {
                DataContext = _mainViewModel,
            };
            _trayWindow = new TrayWindowController(_mainWindow);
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
            _shutdown = new PanelShutdownCoordinator(
                async action => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action),
                QuiesceUi, GetCleanupTask,
                () =>
                {
                    HideTrayIcons();
                    _allowLifetimeShutdown = true;
                    desktop.Shutdown();
                }, ReportShutdownError);
            _updates.Start();
            desktop.ShutdownRequested += (_, args) =>
            {
                if (_allowLifetimeShutdown) return;
                args.Cancel = true;
                QueueExit(desktop);
            };
            desktop.Exit += (_, _) =>
            {
                // Also cover direct lifetime shutdown by the platform. Never block its dispatcher.
                QuiesceUi();
                _ = GetCleanupTask();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private async Task StartApiAsync(PanelApiServer server, MainWindowViewModel viewModel)
    {
        try
        {
            await server.StartAsync();
            if (_isExiting) return;
            viewModel.SetApiState("API online", isHealthy: true);
            if (Program.LoginConfiguration is not null)
                await Task.Run(_managedServices.StartLoginServices);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.WriteLine($"ServerPanel API failed to start: {exception}");
            if (!_isExiting) viewModel.SetApiState("API startup failed", isHealthy: false);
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
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            QueueExit(desktop);
    }

    private void QueueExit(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_exitQueued) return;
        _exitQueued = true;
        // Let the native context-menu callback return before disposing its tray icon/window.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_shutdown is not null) _ = _shutdown.RequestAsync();
            else { _isExiting = true; _allowLifetimeShutdown = true; desktop.Shutdown(); }
        });
    }

    private void HideTrayIcons()
    {
        if (_trayDisposed) return;
        _trayDisposed = true;
        if (TrayIcon.GetIcons(this) is not { } icons) return;
        foreach (var icon in icons)
        {
            try { icon.IsVisible = false; icon.Dispose(); }
            catch (Exception exception) { ReportShutdownError(exception); }
        }
    }

    private void QuiesceUi()
    {
        if (_uiQuiesced) return;
        _uiQuiesced = true;
        _isExiting = true;
        void Attempt(Action action) { try { action(); } catch (Exception exception) { ReportShutdownError(exception); } }
        Attempt(HideTrayIcons);
        Attempt(() => _relay?.Stop());
        Attempt(() => _control?.Stop());
        Attempt(() => _relayStatusTimer?.Stop());
        Attempt(() => _managedServices.AttentionRequired -= OnAttentionRequired);
        Attempt(_managedServices.StopMonitoring);
        Attempt(_notificationExpiry.Stop);
        Attempt(_notifier.Dispose);
        Attempt(() => _updates?.Dispose());
        Attempt(() => _trayWindow?.Dispose());
        Attempt(() => _mainViewModel?.Dispose());
        if (_mainWindow is not null) _mainWindow.IsEnabled = false;
    }

    private Task GetCleanupTask()
    {
        lock (_cleanupGate) return _cleanupTask ??= Task.Run(async () =>
        {
            try { await _apiStartup.ConfigureAwait(false); }
            catch (Exception exception) { ReportShutdownError(exception); }
            try { if (_relay is not null) await _relay.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { ReportShutdownError(exception); }
            try { if (_control is not null) await _control.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { ReportShutdownError(exception); }
            try { if (_apiServer is not null) await _apiServer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { ReportShutdownError(exception); }
            try { _accounts?.Dispose(); }
            catch (Exception exception) { ReportShutdownError(exception); }
            try { _managedServices.Dispose(); }
            catch (Exception exception) { ReportShutdownError(exception); }
            try { _store.Dispose(); }
            catch (Exception exception) { ReportShutdownError(exception); }
        });
    }

    private static void ReportShutdownError(Exception exception) =>
        System.Diagnostics.Trace.WriteLine($"ServerPanel shutdown: {exception}");

    private void ShowMainWindow()
    {
        if (_mainWindow is null || _exitQueued || _isExiting)
            return;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = _mainWindow;

        _trayWindow?.Show();
    }
}
