using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    public PanelUpdateViewModel? Updates { get; set; }
    public SecuritySettingsViewModel? Security { get; set; }
    [ObservableProperty] private int _hostActivityTabIndex;
    [ObservableProperty] private string _relayStatus = "Relay disabled";
    private int _activeServiceActions;
    public bool HasActiveOperations => Volatile.Read(ref _activeServiceActions) != 0 ||
        Security?.IsBusy == true ||
        SendConsoleInputCommand.IsRunning ||
        StartHostCommand.IsRunning || StopHostCommand.IsRunning || RestartHostCommand.IsRunning ||
        StartHostBranchCommand.IsRunning || StopHostBranchCommand.IsRunning || RestartHostBranchCommand.IsRunning ||
        StartManagedServiceCommand.IsRunning || StopManagedServiceCommand.IsRunning || RestartManagedServiceCommand.IsRunning ||
        RemoveManagedServiceCommand.IsRunning || SaveManagedServiceSettingsCommand.IsRunning || BackupDatabaseCommand.IsRunning;
    private readonly HostRegistry _registry;
    private readonly ManagedServiceManager _managedServices;
    private readonly TimeProvider _timeProvider;
    private readonly WindowsLoginStartup? _loginStartup;
    private readonly DispatcherTimer? _statusTimer;
    private readonly BackgroundRefresh<PanelUiSnapshot>? _backgroundRefresh;
    private PanelUiSnapshot? _snapshot;
    private bool _applyingSnapshot;
    public bool IsApplyingSnapshot => _applyingSnapshot;
    private string? _snapshotEditorServiceId;
    private string? _pendingServiceId;
    private int _fullSnapshotRequested;
    [ObservableProperty] private string _localStopCaption = "Stop";

    public ForceStopTarget? GetSelectedForceStopTarget() => IsServicesSection && DetailsTabIndex == 0 && SelectedManagedService is
    { IsRunning: true, ProcessId: { } pid, ProcessStartedUtc: { } started } service
        ? new ForceStopTarget(service.Id, pid, started)
        : null;

    public Task ForceStopManagedServiceAsync(ForceStopTarget target) => RunManagedServiceAction(() =>
    {
        if (!_managedServices.ForceStop(target))
            throw new InvalidOperationException("Process identity changed; force stop cancelled.");
    }, "Force-stopped");
    [ObservableProperty] private string _selectedSection = "Hosts";
    public bool IsHostsSection => SelectedSection == "Hosts";
    public bool IsServicesSection => SelectedSection == "Services";
    public bool IsEventsSection => SelectedSection == "Events";
    public bool IsSettingsSection => SelectedSection == "Settings";
    public bool ShowHostDetails => IsHostsSection && HasSelectedHost;
    public bool ShowServiceDetails => IsServicesSection && HasSelectedManagedService;
    public bool HasDetailsSelection => ShowHostDetails || ShowServiceDetails;
    [ObservableProperty] private int _detailsTabIndex;
    public int ContentColumnSpan => IsEventsSection || IsSettingsSection ? 2 : 1;
    public string SectionTitle => SelectedSection switch
    {
        "Services" => "Local services",
        "Events" => "Events",
        "Settings" => "Settings",
        _ => "Connected hosts",
    };

    [RelayCommand]
    private void Navigate(string section)
    {
        if (section is not ("Hosts" or "Services" or "Events" or "Settings")) return;
        SelectedSection = section;
        if (IsHostsSection && SelectedHost is null) SelectedHost = Hosts.FirstOrDefault();
        if (IsServicesSection && SelectedManagedService is null) SelectedManagedService = ManagedServices.FirstOrDefault();
    }

    partial void OnSelectedSectionChanged(string value)
    {
        foreach (var property in new[] { nameof(IsHostsSection), nameof(IsServicesSection), nameof(IsEventsSection),
                     nameof(IsSettingsSection), nameof(ShowHostDetails), nameof(ShowServiceDetails), nameof(HasDetailsSelection), nameof(ContentColumnSpan), nameof(SectionTitle) })
            OnPropertyChanged(property);
        RefreshOutput();
        Security?.SetVisible(IsSettingsSection);
    }

    [ObservableProperty] private HostItemViewModel? _selectedHost;
    [ObservableProperty] private int _totalHosts;
    [ObservableProperty] private int _onlineHosts;
    [ObservableProperty] private string _requestRate = "0 / min";
    [ObservableProperty] private string _averageCpu = "0%";
    [ObservableProperty] private string _lastAction = "Waiting for hosts to connect";
    [ObservableProperty] private string _storageStatus = "No stored samples";
    [ObservableProperty] private string _apiStatus = "API starting";
    [ObservableProperty] private string _apiStatusColor = "#F6C85F";
    [ObservableProperty] private ManagedServiceItemViewModel? _selectedManagedService;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowHostDetails)), NotifyPropertyChangedFor(nameof(HasDetailsSelection))] private bool _hasSelectedHost;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowServiceDetails)), NotifyPropertyChangedFor(nameof(HasDetailsSelection))] private bool _hasSelectedManagedService;
    [ObservableProperty] private string _managedServiceStatus = "Select a local service";
    [ObservableProperty] private string _managedServiceArguments = string.Empty;
    [ObservableProperty] private string _managedServiceWorkingDirectory = string.Empty;
    [ObservableProperty] private string _managedServiceCategory = "Other";
    [ObservableProperty] private bool _managedServiceAutoRestart;
    [ObservableProperty] private bool _managedServiceStartAtLogin;
    [ObservableProperty] private bool _managedServiceConsoleInputEnabled;
    [ObservableProperty] private bool _panelStartAtLogin;
    public bool CanConfigureLoginStartup => _loginStartup is not null;
    [ObservableProperty] private int _managedServiceMaxRestartAttempts = 3;
    [ObservableProperty] private string _managedServiceHealthCheckUrl = string.Empty;
    [ObservableProperty] private bool _managedServiceForceStop;
    [ObservableProperty] private int _managedServiceStopTimeoutSeconds = 3;
    [ObservableProperty] private string _managedServiceEnvironment = string.Empty;
    [ObservableProperty] private string _managedServiceSecretReferences = string.Empty;
    [ObservableProperty] private string _applicationSearch = string.Empty;
    [ObservableProperty] private string _selectedCategory = "All categories";
    [ObservableProperty] private string _selectedEventPeriod = "All retained history";
    public IReadOnlyList<string> EventPeriods { get; } = ["Last hour", "Last 24 hours", "Last 7 days", "All retained history"];

    public ObservableCollection<HostItemViewModel> Hosts { get; } = [];
    public ObservableCollection<ManagedServiceItemViewModel> ManagedServices { get; } = [];
    public ObservableCollection<ManagedServiceEventItemViewModel> ManagedServiceEvents { get; } = [];
    public ObservableCollection<ManagedServiceEventItemViewModel> AllManagedServiceEvents { get; } = [];
    public ObservableCollection<string> Categories { get; } = ["All categories"];
    public ObservableCollection<MetricBarViewModel> CpuHistory { get; } = [];
    public ObservableCollection<HostMessageItemViewModel> HostMessages { get; } = [];
    public ObservableCollection<HostCommandItemViewModel> HostCommands { get; } = [];
    public ObservableCollection<HostMessageItemViewModel> AllHostMessages { get; } = [];
    [ObservableProperty] private string _latestHostMessage = "No host messages yet";
    [ObservableProperty] private string _historySummary = "No stored history";
    public string ApiAddress { get; }
    public string StorageDescription => _registry.StorageDescription;

    public MainWindowViewModel() : this(new HostRegistry(), new ManagedServiceManager(null), "http://127.0.0.1:5088", false) { }

    public MainWindowViewModel(HostRegistry registry, ManagedServiceManager managedServices,
        string apiAddress = "http://127.0.0.1:5088", bool startStatusTimer = true, TimeProvider? timeProvider = null,
        WindowsLoginStartup? loginStartup = null)
    {
        _registry = registry;
        _managedServices = managedServices;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _loginStartup = loginStartup;
        try { _panelStartAtLogin = _loginStartup?.IsEnabled ?? false; }
        catch (Exception exception) { LastAction = $"Windows startup status unavailable: {exception.GetType().Name}"; }
        ApiAddress = apiAddress;
        if (startStatusTimer)
            _backgroundRefresh = new BackgroundRefresh<PanelUiSnapshot>(LoadSnapshotAsync,
                async action => { await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Background); },
                ApplySnapshot, exception => LastAction = $"Refresh delayed: {exception.GetType().Name}");
        RefreshFromRegistry();
        _registry.MessagesChanged += OnMessagesChanged;
        _registry.OutputChanged += OnOutputChanged;
        _managedServices.OutputChanged += OnOutputChanged;
        if (startStatusTimer)
        {
            _registry.HeartbeatRecorded += OnHeartbeatRecorded;
            _managedServices.StateChanged += OnManagedServiceStateChanged;
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _statusTimer.Tick += (_, _) => RequestDataSnapshot();
            _statusTimer.Start();
        }
    }

    public void Dispose()
    {
        _registry.HeartbeatRecorded -= OnHeartbeatRecorded;
        _registry.MessagesChanged -= OnMessagesChanged;
        _registry.OutputChanged -= OnOutputChanged;
        _managedServices.OutputChanged -= OnOutputChanged;
        _managedServices.StateChanged -= OnManagedServiceStateChanged;
        _statusTimer?.Stop();
        _backgroundRefresh?.Dispose();
        Security?.Dispose();
    }

    public void SetApiState(string status, bool isHealthy)
    {
        void Apply()
        {
            ApiStatus = status;
            ApiStatusColor = isHealthy ? "#56D69A" : "#FF6B7A";
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }
}

