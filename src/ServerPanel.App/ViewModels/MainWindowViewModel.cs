using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel : ViewModelBase, IDisposable
{
    private readonly HostRegistry _registry;
    private readonly DispatcherTimer? _statusTimer;
    private int _heartbeatRefreshPending;

    [ObservableProperty] private HostItemViewModel? _selectedHost;
    [ObservableProperty] private int _totalHosts;
    [ObservableProperty] private int _onlineHosts;
    [ObservableProperty] private string _requestRate = "0 / min";
    [ObservableProperty] private string _averageCpu = "0%";
    [ObservableProperty] private string _lastAction = "Waiting for hosts to connect";
    [ObservableProperty] private string _storageStatus = "No stored samples";
    [ObservableProperty] private string _apiStatus = "API starting";
    [ObservableProperty] private string _apiStatusColor = "#F6C85F";

    public ObservableCollection<HostItemViewModel> Hosts { get; } = [];
    public ObservableCollection<MetricBarViewModel> CpuHistory { get; } = [];
    [ObservableProperty] private string _historySummary = "No stored history";
    public string ApiAddress { get; }
    public string StorageDescription => _registry.StorageDescription;

    public MainWindowViewModel() : this(new HostRegistry(), "http://127.0.0.1:5088", false) { }

    public MainWindowViewModel(HostRegistry registry, string apiAddress = "http://127.0.0.1:5088", bool startStatusTimer = true)
    {
        _registry = registry;
        ApiAddress = apiAddress;
        RefreshFromRegistry();
        if (startStatusTimer)
        {
            _registry.HeartbeatRecorded += OnHeartbeatRecorded;
            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _statusTimer.Tick += (_, _) => RefreshFromRegistry();
            _statusTimer.Start();
        }
    }

    public void Dispose()
    {
        _registry.HeartbeatRecorded -= OnHeartbeatRecorded;
        _statusTimer?.Stop();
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
        if (Interlocked.Exchange(ref _heartbeatRefreshPending, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            try { RefreshFromRegistry(); }
            finally { Volatile.Write(ref _heartbeatRefreshPending, 0); }
        });
    }

    private void RefreshFromRegistry()
    {
        var selectedId = SelectedHost?.Id;
        Hosts.Clear();
        foreach (var snapshot in _registry.GetHosts()) Hosts.Add(new HostItemViewModel(snapshot));
        SelectedHost = Hosts.FirstOrDefault(x => x.Id == selectedId) ?? Hosts.FirstOrDefault();
        var summary = _registry.GetSummary();
        TotalHosts = summary.TotalHosts;
        OnlineHosts = summary.OnlineHosts;
        RequestRate = $"{summary.RequestsPerMinute:N0} / min";
        AverageCpu = $"{summary.AverageCpuPercent:N0}%";
        var storage = _registry.GetStorageInfo();
        StorageStatus = $"{storage.StoredHeartbeatSamples:N0} samples · {storage.PendingCommands:N0} queued";
    }

    partial void OnSelectedHostChanged(HostItemViewModel? value)
    {
        CpuHistory.Clear();
        if (value is null)
        {
            HistorySummary = "No stored history";
            return;
        }

        var history = _registry.GetHeartbeatHistory(value.Id, 36);
        foreach (var sample in history)
            CpuHistory.Add(new MetricBarViewModel(Math.Max(2, sample.CpuPercent * 0.44), sample.CpuPercent));

        HistorySummary = history.Count == 0
            ? "No stored history"
            : $"{history.Count} samples · {history[0].RecordedAtUtc.ToLocalTime():HH:mm:ss}–{history[^1].RecordedAtUtc.ToLocalTime():HH:mm:ss}";
    }

    [RelayCommand]
    private void SendCommand(string action)
    {
        if (SelectedHost is null) { LastAction = "Select a host first"; return; }
        try
        {
            _registry.EnqueueCommand(SelectedHost.Id, action);
            LastAction = $"{action.ToUpperInvariant()} queued for {SelectedHost.Name}";
        }
        catch (Exception exception) { LastAction = exception.Message; }
    }

    [RelayCommand] private void StartHost() => SendCommand("start");
    [RelayCommand] private void StopHost() => SendCommand("stop");
    [RelayCommand] private void RestartHost() => SendCommand("restart");
}

public sealed record MetricBarViewModel(double Height, double CpuPercent);

public sealed class HostItemViewModel
{
    public HostItemViewModel(HostSnapshot snapshot)
    {
        Id = snapshot.Id; Name = snapshot.Name; Environment = snapshot.Environment; Address = snapshot.Address;
        CpuPercent = snapshot.CpuPercent; Memory = $"{snapshot.MemoryMb:N0} MB";
        RequestRate = $"{snapshot.RequestsPerMinute:N0} rpm"; ErrorRate = $"{snapshot.ErrorRatePercent:N2}%";
        Version = snapshot.Version; Health = snapshot.Health; Uptime = FormatUptime(snapshot.UptimeSeconds);
        var age = DateTimeOffset.UtcNow - snapshot.LastSeenUtc;
        Status = age <= TimeSpan.FromSeconds(15) ? "ONLINE" : age <= TimeSpan.FromSeconds(45) ? "STALE" : "OFFLINE";
        StatusColor = Status switch { "ONLINE" => "#56D69A", "STALE" => "#F6C85F", _ => "#FF6B7A" };
        LastSeen = age.TotalSeconds < 2 ? "just now" : $"{Math.Floor(age.TotalSeconds)}s ago";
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

    private static string FormatUptime(long seconds)
    {
        var uptime = TimeSpan.FromSeconds(seconds);
        return uptime.TotalDays >= 1 ? $"{uptime.Days}d {uptime.Hours}h" : $"{uptime.Hours}h {uptime.Minutes}m";
    }
}
