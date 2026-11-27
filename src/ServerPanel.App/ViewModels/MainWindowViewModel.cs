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
    [ObservableProperty] private string _outputText = string.Empty;
    [ObservableProperty] private string _outputSummary = "No captured output yet";
    [ObservableProperty] private IReadOnlyList<FormattedOutputGroup> _outputGroups = [];
    [ObservableProperty] private bool _showRawOutput;
    [ObservableProperty] private string _consoleInputText = string.Empty;
    [ObservableProperty] private string _consoleInputStatus = string.Empty;
    [ObservableProperty] private bool _canSendConsoleInput;
    private string? _consoleTarget;
    public string? ConsoleContextKey => _consoleTarget;
    [ObservableProperty] private IReadOnlyList<OutputLine> _outputRecords = [];

    private void RefreshConsoleTarget()
    {
        if (_applyingSnapshot) return;
        var key = ShowHostDetails && SelectedHost is { } host ? $"host/{host.Id}/{host.SessionId}" :
            ShowServiceDetails && SelectedManagedService is { } service ? $"service/{service.Id}/{service.ProcessId}/{service.ProcessStartedUtc:O}" : null;
        if (_consoleTarget != key)
        {
            _consoleTarget = key;
            OnPropertyChanged(nameof(ConsoleContextKey));
            ConsoleInputText = string.Empty;
            ConsoleInputStatus = string.Empty;
        }
        var wasAvailable = CanSendConsoleInput;
        CanSendConsoleInput = ShowHostDetails && SelectedHost is { SupportsConsoleInput: true, SessionId: not null, Status: "ONLINE" } ||
            ShowServiceDetails && SelectedManagedService is { CanWriteInput: true, IsRunning: true };
        if (CanSendConsoleInput && !wasAvailable) ConsoleInputStatus = string.Empty;
        if (!CanSendConsoleInput)
            ConsoleInputStatus = ShowHostDetails ? "Client must announce supportsConsoleInput=true and a sessionId in a fresh heartbeat."
                : "stdin unavailable: start/restart this service through the panel. Reattached processes have no stdin pipe.";
    }

    [RelayCommand]
    private async Task SendConsoleInput()
    {
        var key = _consoleTarget;
        var text = ConsoleInputText;
        var host = ShowHostDetails ? SelectedHost : null;
        var service = ShowServiceDetails ? SelectedManagedService : null;
        try
        {
            if (!CanSendConsoleInput) throw new InvalidOperationException("Console input is unavailable for this selection.");
            ConsoleInput.Validate(text);
            if (host is not null)
            {
                await Task.Run(() =>
                {
                    _registry.EnqueueCommand(host.Id, "console", text, host.SessionId);
                });
            }
            else if (service is { ProcessId: { } pid, ProcessStartedUtc: { } started })
                await Task.Run(() => _managedServices.SendInputAsync(service.Id, pid, started, text));
            else throw new InvalidOperationException("The selected process is not running.");
            if (_consoleTarget != key) return;
            if (ConsoleInputText == text) ConsoleInputText = string.Empty;
            ConsoleInputStatus = host is null ? "Written to stdin; execution is not confirmed." : "Console command queued for this session (valid for 60s). Await the client's ACK/output.";
            RequestDataSnapshot();
        }
        catch (Exception exception)
        {
            if (_consoleTarget == key) ConsoleInputStatus = exception is OperationCanceledException
                ? "Console write timed out; delivery is uncertain. Do not resend without checking the process output."
                : exception.Message;
        }
    }
    private int _outputRefreshPending;
    private int _outputTabVisible;

    [RelayCommand] private void OpenSelectedRecord() { DetailsTabIndex = 0; RefreshOutput(); }

    partial void OnDetailsTabIndexChanged(int value)
    {
        Volatile.Write(ref _outputTabVisible, value == 1 ? 1 : 0);
        RefreshOutput();
    }

    private void OnOutputChanged(object? sender, EventArgs args)
    {
        if (_backgroundRefresh is not null)
        {
            if (Volatile.Read(ref _outputTabVisible) == 1) _backgroundRefresh.Request();
            return;
        }
        if (Interlocked.Exchange(ref _outputRefreshPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            try { RefreshOutput(); }
            finally { Volatile.Write(ref _outputRefreshPending, 0); }
        });
    }

    private void RefreshOutput()
    {
        RefreshConsoleTarget();
        RequestSnapshot();
        if (_backgroundRefresh is not null)
        {
            var matches = _snapshot?.Query is { } query && query.ReadOutput && DetailsTabIndex == 1 &&
                (ShowHostDetails && query.HostId == SelectedHost?.Id || ShowServiceDetails && query.ServiceId == SelectedManagedService?.Id);
            ApplyOutput(matches ? _snapshot!.Output : []);
            return;
        }
        IReadOnlyList<OutputLine> lines = ShowHostDetails && SelectedHost is { } host
            ? _registry.GetOutput(host.Id)
            : ShowServiceDetails && SelectedManagedService is { } service
                ? _managedServices.GetOutput(service.Id) : [];
        ApplyOutput(lines);
    }

    private void ApplyOutput(IReadOnlyList<OutputLine> lines)
    {
        OutputSummary = lines.Count == 0 ? "No captured output yet · client hosts must send output through the API"
            : $"Latest {lines.Count} / {LatestOutput.Capacity} records · older output is overwritten";
        var text = string.Join(Environment.NewLine, lines.Select(line => $"[{line.RecordedAtUtc.ToLocalTime():HH:mm:ss.fff}] [{line.Stream}] {line.Text}"));
        if (OutputText != text || !OutputRecords.Select(line => line.Sequence).SequenceEqual(lines.Select(line => line.Sequence)))
        {
            OutputRecords = lines.ToArray();
            OutputText = text;
            OutputGroups = OutputFormatter.Format(lines);
        }
    }

    public void SetWindowVisible(bool visible)
    {
        if (visible) Interlocked.Exchange(ref _fullSnapshotRequested, 1);
        _backgroundRefresh?.SetEnabled(visible);
        Security?.SetVisible(visible && IsSettingsSection);
    }

    private void RequestSnapshot()
    {
        if (!_applyingSnapshot) RequestDataSnapshot();
    }

    private void RequestDataSnapshot()
    {
        Interlocked.Exchange(ref _fullSnapshotRequested, 1);
        _backgroundRefresh?.Request();
    }

    private PanelUiQuery CaptureQuery()
    {
        var period = GetEventPeriod();
        return new PanelUiQuery(ShowHostDetails ? SelectedHost?.Id : null,
            ShowServiceDetails ? SelectedManagedService?.Id : null, DetailsTabIndex == 1, period.From, period.To,
            Interlocked.Exchange(ref _fullSnapshotRequested, 0) == 0 && _snapshot is not null);
    }

    private IReadOnlyList<ManagedServiceSnapshot> ReadServices() => _backgroundRefresh is null
        ? _managedServices.GetServices() : _snapshot?.Services ?? [];

    private async Task<PanelUiSnapshot> LoadSnapshotAsync(CancellationToken cancellation)
    {
        var request = await Dispatcher.UIThread.InvokeAsync(() => (Query: CaptureQuery(), Previous: _snapshot), DispatcherPriority.Background, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return await Task.Run(() => PanelUiSnapshot.Read(_registry, _managedServices, request.Query, request.Previous), cancellation).ConfigureAwait(false);
    }

    private void ApplySnapshot(PanelUiSnapshot snapshot)
    {
        _snapshot = snapshot;
        _snapshotEditorServiceId = SelectedManagedService?.Id;
        _applyingSnapshot = true;
        try
        {
            if (snapshot.Query.OutputOnly) { RefreshOutput(); return; }
            RefreshFromRegistry();
            if (_pendingServiceId is { } id && ManagedServices.FirstOrDefault(service => service.Id == id) is { } added)
            {
                _pendingServiceId = null;
                SelectedManagedService = added;
                RequestDataSnapshot();
            }
        }
        finally { _applyingSnapshot = false; _snapshotEditorServiceId = null; RefreshConsoleTarget(); }
    }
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

    private void OnHeartbeatRecorded(object? sender, HostHeartbeatEventArgs eventArgs)
    {
        RequestDataSnapshot();
    }

    private void RefreshFromRegistry()
    {
        var selectedId = SelectedHost?.Id;
        Hosts.Clear();
        string? previousCategory = null;
        foreach (var snapshot in _registry.GetHosts().Where(MatchesFilter))
        {
            Hosts.Add(new HostItemViewModel(snapshot, !string.Equals(previousCategory, snapshot.Category, StringComparison.OrdinalIgnoreCase)));
            previousCategory = snapshot.Category;
        }
        if (SelectedManagedService is null)
            SelectedHost = Hosts.FirstOrDefault(x => x.Id == selectedId) ?? Hosts.FirstOrDefault();
        var summary = _registry.GetSummary();
        TotalHosts = summary.TotalHosts;
        OnlineHosts = summary.OnlineHosts;
        RequestRate = $"{summary.RequestsPerMinute:N0} / min";
        AverageCpu = $"{summary.AverageCpuPercent:N0}%";
        var storage = _backgroundRefresh is null ? _registry.GetStorageInfo() : _snapshot?.Storage;
        if (storage is not null) StorageStatus = $"{storage.StoredHeartbeatSamples:N0} samples · {storage.PendingCommands:N0} queued";
        RefreshManagedServices();
        RefreshAllManagedServiceEvents();
        RefreshCategories();
        RefreshHostMessages();
        RefreshOutput();
    }

    private void OnMessagesChanged(object? sender, EventArgs args)
    {
        if (_backgroundRefresh is not null) { RequestDataSnapshot(); return; }
        if (Dispatcher.UIThread.CheckAccess()) RefreshHostMessages();
        else Dispatcher.UIThread.Post(RefreshHostMessages);
    }

    private void RefreshHostMessages()
    {
        HostMessages.Clear();
        HostCommands.Clear();
        if (SelectedHost is { } selected)
        {
            foreach (var command in _backgroundRefresh is null ? _registry.GetCommandHistory(selected.Id, 20)
                         : _snapshot?.Query.HostId == selected.Id ? _snapshot.Commands : [])
                HostCommands.Add(new HostCommandItemViewModel(command));
            foreach (var message in _backgroundRefresh is null ? _registry.GetMessages(selected.Id, 20)
                         : _snapshot?.Query.HostId == selected.Id ? _snapshot.SelectedMessages : [])
                HostMessages.Add(new HostMessageItemViewModel(message, selected.Name));
        }
        AllHostMessages.Clear();
        var period = GetEventPeriod();
        var messages = _backgroundRefresh is null ? _registry.GetMessages(limit: 500) : _snapshot?.Messages ?? [];
        foreach (var message in messages)
        {
            var host = _registry.GetHost(message.HostId);
            if (host is null || !MatchesFilter(host) ||
                period.From is { } from && message.CreatedAtUtc < from ||
                period.To is { } to && message.CreatedAtUtc >= to) continue;
            AllHostMessages.Add(new HostMessageItemViewModel(message, host.Name));
            if (AllHostMessages.Count >= 100) break;
        }
        var latest = messages.FirstOrDefault();
        LatestHostMessage = latest is null ? "No host messages yet"
            : $"{_registry.GetHost(latest.HostId)?.Name ?? latest.HostId}: {latest.Message}";
    }

    [RelayCommand] private void ShowHostMessages() => Navigate("Events");

    private void RefreshManagedServices()
    {
        var selectedId = SelectedManagedService?.Id;
        ManagedServices.Clear();
        string? previousCategory = null;
        foreach (var service in ReadServices().Where(service => MatchesFilter(service.Profile)))
        {
            ManagedServices.Add(new ManagedServiceItemViewModel(service,
                !string.Equals(previousCategory, service.Profile.Category, StringComparison.OrdinalIgnoreCase)));
            previousCategory = service.Profile.Category;
        }
        if (selectedId is not null)
            SelectedManagedService = ManagedServices.FirstOrDefault(service => service.Id == selectedId);
    }

    private void OnManagedServiceStateChanged(object? sender, EventArgs eventArgs) => RequestDataSnapshot();

    partial void OnApplicationSearchChanged(string value)
    {
        RefreshFromRegistry();
    }

    partial void OnSelectedCategoryChanged(string value)
    {
        RefreshFromRegistry();
    }

    partial void OnSelectedManagedServiceChanged(ManagedServiceItemViewModel? value)
    {
        HasSelectedManagedService = value is not null;
        ManagedServiceStatus = value is null
            ? "Select a local service"
            : value.IsRunning ? $"{value.Status} · PID {value.ProcessId} · {value.Uptime}" : value.LastExit ?? "Stopped";
        if (!(_applyingSnapshot && _snapshotEditorServiceId is not null &&
              (value is null || value.Id == _snapshotEditorServiceId)))
        {
            ManagedServiceArguments = value?.Arguments ?? string.Empty;
            ManagedServiceWorkingDirectory = value?.WorkingDirectory ?? string.Empty;
            ManagedServiceCategory = value?.Category ?? "Other";
            ManagedServiceAutoRestart = value?.AutoRestart ?? false;
            ManagedServiceStartAtLogin = value?.StartAtLogin ?? false;
            ManagedServiceConsoleInputEnabled = value?.ConsoleInputEnabled ?? false;
            ManagedServiceMaxRestartAttempts = value?.MaxRestartAttempts ?? 3;
            ManagedServiceHealthCheckUrl = value?.HealthCheckUrl ?? string.Empty;
            ManagedServiceForceStop = value?.ForceStop ?? false;
            ManagedServiceStopTimeoutSeconds = value?.StopTimeoutSeconds ?? 3;
            ManagedServiceEnvironment = ServiceEnvironment.Format(value?.EnvironmentVariables, false);
            ManagedServiceSecretReferences = ServiceEnvironment.Format(value?.EnvironmentVariables, true);
        }
        RefreshManagedServiceEvents(value?.Id);
        if (value is not null && SelectedHost is not null)
            SelectedHost = null;
        RefreshOutput();
    }

    partial void OnSelectedHostChanged(HostItemViewModel? value)
    {
        HasSelectedHost = value is not null;
        RefreshOutput();
        RefreshHostMessages();
        if (value is not null && SelectedManagedService is not null)
            SelectedManagedService = null;
        CpuHistory.Clear();
        if (value is null)
        {
            HistorySummary = "No stored history";
            return;
        }

        var history = _backgroundRefresh is null ? _registry.GetHeartbeatHistory(value.Id, 36)
            : _snapshot?.Query.HostId == value.Id ? _snapshot.History : [];
        foreach (var sample in history)
            CpuHistory.Add(new MetricBarViewModel(Math.Max(2, sample.CpuPercent * 0.44), sample.CpuPercent));

        HistorySummary = history.Count == 0
            ? "No stored history"
            : $"{history.Count} samples · {history[0].RecordedAtUtc.ToLocalTime():HH:mm:ss}–{history[^1].RecordedAtUtc.ToLocalTime():HH:mm:ss}";
    }

    private async Task SendCommand(string action)
    {
        if (SelectedHost is null) { LastAction = "Select a host first"; return; }
        var host = SelectedHost;
        try
        {
            await Task.Run(() => _registry.EnqueueCommand(host.Id, action));
            LastAction = $"{action.ToUpperInvariant()} queued for {host.Name} (valid for 60s)";
            RefreshHostMessages();
            RequestSnapshot();
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand] private Task StartHost() => SendCommand("start");
    [RelayCommand] private Task StopHost() => SendCommand("stop");
    [RelayCommand] private Task RestartHost() => SendCommand("restart");

    public async Task AddManagedService(string executablePath)
    {
        try
        {
            var profile = await Task.Run(() => _managedServices.AddExecutable(executablePath));
            _pendingServiceId = _backgroundRefresh is null ? null : profile.Id;
            RefreshManagedServices();
            SelectedManagedService = ManagedServices.FirstOrDefault(service => service.Id == profile.Id);
            RequestSnapshot();
            LastAction = $"Added local service {profile.Name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private Task StartManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return Task.CompletedTask; }
        var id = SelectedManagedService.Id;
        return RunManagedServiceAction(() => _managedServices.Start(id), "Started");
    }

    [RelayCommand]
    private Task StopManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return Task.CompletedTask; }
        var id = SelectedManagedService.Id;
        return RunManagedServiceAction(() => _managedServices.Stop(id), "Stopped");
    }

    [RelayCommand]
    private Task RestartManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return Task.CompletedTask; }
        var id = SelectedManagedService.Id;
        return RunManagedServiceAction(() => _managedServices.Restart(id), "Restarted");
    }

    [RelayCommand]
    private async Task RemoveManagedService()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return; }
        var service = SelectedManagedService;
        try
        {
            await Task.Run(() => _managedServices.Remove(service.Id));
            SelectedManagedService = null;
            RefreshManagedServices();
            RequestSnapshot();
            LastAction = $"Removed {service.Name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private async Task SaveManagedServiceSettings()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return; }
        try
        {
            var selectedId = SelectedManagedService.Id;
            var arguments = ManagedServiceArguments;
            var directory = ManagedServiceWorkingDirectory;
            var category = ManagedServiceCategory;
            var restart = ManagedServiceAutoRestart;
            var attempts = ManagedServiceMaxRestartAttempts;
            var health = ManagedServiceHealthCheckUrl;
            var force = ManagedServiceForceStop;
            var timeout = ManagedServiceStopTimeoutSeconds;
            var environment = ServiceEnvironment.Parse(ManagedServiceEnvironment, ManagedServiceSecretReferences);
            var login = ManagedServiceStartAtLogin;
            var console = ManagedServiceConsoleInputEnabled;
            await Task.Run(() => _managedServices.UpdateLaunchSettings(selectedId, arguments, directory,
                category, restart, attempts, health, force, timeout, environment, login, console));
            RefreshManagedServices();
            SelectedManagedService = ManagedServices.FirstOrDefault(service => service.Id == selectedId);
            LastAction = $"Saved launch settings for {SelectedManagedService?.Name}";
            RequestSnapshot();
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private async Task OpenManagedServiceLogs()
    {
        if (SelectedManagedService is null) { LastAction = "Select a local service first"; return; }
        try
        {
            var id = SelectedManagedService.Id;
            var name = SelectedManagedService.Name;
            await Task.Run(() => _managedServices.OpenLogDirectory(id));
            LastAction = $"Opened logs for {name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private void ApplyPanelLoginStartup()
    {
        try
        {
            if (_loginStartup is null) throw new PlatformNotSupportedException("Windows startup is unavailable.");
            _loginStartup.Apply(PanelStartAtLogin);
            LastAction = PanelStartAtLogin ? "Windows startup enabled for this EXE and database" : "Windows startup disabled";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand]
    private async Task BackupDatabase()
    {
        try { LastAction = $"Backup saved: {await Task.Run(_managedServices.CreateBackup)}"; }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    partial void OnSelectedEventPeriodChanged(string value)
    {
        RefreshManagedServiceEvents(SelectedManagedService?.Id);
        RefreshAllManagedServiceEvents();
        RefreshHostMessages();
        RequestSnapshot();
    }

    private (DateTimeOffset? From, DateTimeOffset? To) GetEventPeriod()
    {
        var duration = SelectedEventPeriod switch
        {
            "Last hour" => TimeSpan.FromHours(1),
            "Last 24 hours" => TimeSpan.FromDays(1),
            "Last 7 days" => TimeSpan.FromDays(7),
            _ => (TimeSpan?)null,
        };
        if (duration is null) return (null, null);
        var now = _timeProvider.GetUtcNow();
        return (now - duration.Value, now.AddTicks(1));
    }

    private void RefreshManagedServiceEvents(string? serviceId)
    {
        ManagedServiceEvents.Clear();
        if (serviceId is null) return;
        var period = GetEventPeriod();
        foreach (var serviceEvent in _backgroundRefresh is null ? _managedServices.GetEvents(serviceId, 20, period.From, period.To)
                     : _snapshot?.Query.ServiceId == serviceId ? _snapshot.ServiceEvents : [])
            ManagedServiceEvents.Add(new ManagedServiceEventItemViewModel(serviceEvent));
    }

    private void RefreshAllManagedServiceEvents()
    {
        var services = ReadServices().ToDictionary(service => service.Profile.Id,
            service => service.Profile, StringComparer.OrdinalIgnoreCase);
        AllManagedServiceEvents.Clear();
        var period = GetEventPeriod();
        foreach (var serviceEvent in _backgroundRefresh is null ? _managedServices.GetAllEvents(100, period.From, period.To) : _snapshot?.Events ?? [])
        {
            services.TryGetValue(serviceEvent.ServiceId, out var profile);
            if (profile is not null && !MatchesFilter(profile)) continue;
            if (profile is null && (SelectedCategory != "All categories" ||
                ApplicationSearch.Trim().Length > 0 &&
                !serviceEvent.ServiceId.Contains(ApplicationSearch.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            AllManagedServiceEvents.Add(new ManagedServiceEventItemViewModel(serviceEvent,
                profile?.Name ?? "Removed service", profile?.Category ?? "Other"));
        }
    }

    private void RefreshCategories()
    {
        var selected = SelectedCategory;
        var categories = _registry.GetHosts().Select(host => host.Category)
            .Concat(ReadServices().Select(service => service.Profile.Category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(category => category, StringComparer.OrdinalIgnoreCase).ToArray();
        var desired = new[] { "All categories" }.Concat(categories).ToArray();
        if (Categories.SequenceEqual(desired, StringComparer.OrdinalIgnoreCase)) return;
        Categories.Clear();
        foreach (var category in desired) Categories.Add(category);
        SelectedCategory = desired.Contains(selected, StringComparer.OrdinalIgnoreCase) ? selected : "All categories";
    }

    private bool MatchesFilter(HostSnapshot host) => MatchesFilter(host.Name, host.Id, host.Category);
    private bool MatchesFilter(ManagedServiceProfile service) => MatchesFilter(service.Name, service.Id, service.Category);
    private bool MatchesFilter(string name, string id, string category)
    {
        if (!string.IsNullOrWhiteSpace(SelectedCategory) && SelectedCategory != "All categories" &&
            !string.Equals(category, SelectedCategory, StringComparison.OrdinalIgnoreCase)) return false;
        var search = ApplicationSearch.Trim();
        return search.Length == 0 || name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            id.Contains(search, StringComparison.OrdinalIgnoreCase) || category.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunManagedServiceAction(Action action, string verb)
    {
        Interlocked.Increment(ref _activeServiceActions);
        var serviceName = SelectedManagedService?.Name ?? "service";
        LastAction = $"{verb} {serviceName}…";
        try
        {
            await Task.Run(action);
            RefreshManagedServices();
            RequestSnapshot();
            LastAction = $"{verb} {serviceName}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
        finally { Interlocked.Decrement(ref _activeServiceActions); }
    }
}

public sealed record MetricBarViewModel(double Height, double CpuPercent);

public sealed class HostCommandItemViewModel(HostCommand command)
{
    public string Status { get; } = $"{command.Action.ToUpperInvariant()} · {command.Status}";
    public string Expires { get; } = $"Valid until {command.ExpiresAtUtc?.ToLocalTime():HH:mm:ss}";
    public string? Result { get; } = command.Result;
}

public sealed class HostMessageItemViewModel(HostMessage message, string hostName)
{
    public string HostName { get; } = hostName;
    public string HostId { get; } = message.HostId;
    public string Message { get; } = message.Message;
    public string CreatedAt { get; } = message.CreatedAtUtc.ToLocalTime().ToString("dd.MM HH:mm:ss");
    public string Source { get; } = message.CommandId is null ? "MESSAGE" : "COMMAND REPLY";
    public string? CommandId { get; } = message.CommandId;
}

public sealed class ManagedServiceEventItemViewModel(ManagedServiceEvent serviceEvent,
    string serviceName = "", string category = "")
{
    public string Kind { get; } = serviceEvent.Kind.ToUpperInvariant();
    public string Message { get; } = serviceEvent.Message;
    public string CreatedAt { get; } = serviceEvent.CreatedAtUtc.ToLocalTime().ToString("dd.MM HH:mm:ss");
    public string KindColor { get; } = serviceEvent.Kind == "Error" ? "#FF6B7A" : "#9C91FF";
    public string ServiceName { get; } = serviceName;
    public string Category { get; } = category;
}

public sealed class ManagedServiceItemViewModel
{
    public ManagedServiceItemViewModel(ManagedServiceSnapshot snapshot, bool startsCategory = false)
    {
        Id = snapshot.Profile.Id;
        Name = snapshot.Profile.Name;
        ExecutablePath = snapshot.Profile.ExecutablePath;
        Arguments = snapshot.Profile.Arguments;
        WorkingDirectory = snapshot.Profile.WorkingDirectory;
        IsRunning = snapshot.IsRunning;
        CanWriteInput = snapshot.CanWriteInput;
        ProcessId = snapshot.ProcessId;
        ProcessStartedUtc = snapshot.Profile.ProcessStartedUtc;
        Status = snapshot.Status;
        StatusColor = snapshot.Status.StartsWith("Unhealthy", StringComparison.OrdinalIgnoreCase)
            ? "#FF6B7A"
            : IsRunning ? "#56D69A" : "#71839C";
        LastExit = snapshot.LastExit;
        Category = snapshot.Profile.Category;
        StartsCategory = startsCategory;
        AutoRestart = snapshot.Profile.AutoRestart;
        StartAtLogin = snapshot.Profile.StartAtLogin;
        ConsoleInputEnabled = snapshot.Profile.ConsoleInputEnabled;
        MaxRestartAttempts = snapshot.Profile.MaxRestartAttempts;
        HealthCheckUrl = snapshot.Profile.HealthCheckUrl;
        ForceStop = snapshot.Profile.ForceStop;
        StopTimeoutSeconds = snapshot.Profile.StopTimeoutSeconds;
        EnvironmentVariables = snapshot.Profile.EnvironmentVariables;
        Uptime = snapshot.IsRunning && snapshot.Profile.ProcessStartedUtc is { } started
            ? FormatManagedUptime(DateTimeOffset.UtcNow - started)
            : "—";
    }

    public string Id { get; }
    public string Name { get; }
    public string ExecutablePath { get; }
    public string Arguments { get; }
    public string WorkingDirectory { get; }
    public bool IsRunning { get; }
    public bool CanWriteInput { get; }
    public int? ProcessId { get; }
    public DateTimeOffset? ProcessStartedUtc { get; }
    public string Status { get; }
    public string StatusColor { get; }
    public string? LastExit { get; }
    public string Category { get; }
    public bool StartsCategory { get; }
    public bool AutoRestart { get; }
    public bool StartAtLogin { get; }
    public bool ConsoleInputEnabled { get; }
    public int MaxRestartAttempts { get; }
    public string HealthCheckUrl { get; }
    public bool ForceStop { get; }
    public int StopTimeoutSeconds { get; }
    public IReadOnlyList<ServiceEnvironmentVariable>? EnvironmentVariables { get; }
    public string Uptime { get; }

    private static string FormatManagedUptime(TimeSpan uptime) => uptime.TotalDays >= 1
        ? $"{(int)uptime.TotalDays}d {uptime.Hours}h"
        : uptime.TotalHours >= 1 ? $"{uptime.Hours}h {uptime.Minutes}m" : $"{Math.Max(0, uptime.Minutes)}m {uptime.Seconds}s";
}

public sealed class HostItemViewModel
{
    public HostItemViewModel(HostSnapshot snapshot, bool startsCategory = false)
    {
        Id = snapshot.Id; Name = snapshot.Name; Environment = snapshot.Environment; Address = snapshot.Address;
        SessionId = snapshot.SessionId; SupportsConsoleInput = snapshot.SupportsConsoleInput;
        CpuPercent = snapshot.CpuPercent; Memory = $"{snapshot.MemoryMb:N0} MB";
        RequestRate = $"{snapshot.RequestsPerMinute:N0} rpm"; ErrorRate = $"{snapshot.ErrorRatePercent:N2}%";
        Version = snapshot.Version; Health = snapshot.Health; Uptime = FormatUptime(snapshot.UptimeSeconds);
        var age = DateTimeOffset.UtcNow - snapshot.LastSeenUtc;
        Status = age <= TimeSpan.FromSeconds(15) ? "ONLINE" : age <= TimeSpan.FromSeconds(45) ? "STALE" : "OFFLINE";
        StatusColor = Status switch { "ONLINE" => "#56D69A", "STALE" => "#F6C85F", _ => "#FF6B7A" };
        LastSeen = HumanTime.Ago(snapshot.LastSeenUtc, DateTimeOffset.UtcNow);
        LastSeenAt = snapshot.LastSeenUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss zzz");
        Category = snapshot.Category;
        StartsCategory = startsCategory;
    }

    public string Id { get; }
    public string Name { get; }
    public string Environment { get; }
    public string Address { get; }
    public double CpuPercent { get; }
    public string Memory { get; }
    public string RequestRate { get; }
    public string ErrorRate { get; }
    public string Version { get; }
    public string Health { get; }
    public string Uptime { get; }
    public string Status { get; }
    public string StatusColor { get; }
    public string LastSeen { get; }
    public string LastSeenAt { get; }
    public string? SessionId { get; }
    public bool SupportsConsoleInput { get; }
    public string Category { get; }
    public bool StartsCategory { get; }

    private static string FormatUptime(long seconds)
    {
        var uptime = TimeSpan.FromSeconds(seconds);
        return uptime.TotalDays >= 1 ? $"{uptime.Days}d {uptime.Hours}h" : $"{uptime.Hours}h {uptime.Minutes}m";
    }
}
