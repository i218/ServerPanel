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

    public ObservableCollection<HostItemViewModel> Hosts { get; } = [];
    public string ApiAddress => "http://127.0.0.1:5088";

    public MainWindowViewModel() : this(new HostRegistry(), false) { }

    public MainWindowViewModel(HostRegistry registry, bool startStatusTimer = true)
    {
        _registry = registry;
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
