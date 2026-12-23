using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel
{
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
}
