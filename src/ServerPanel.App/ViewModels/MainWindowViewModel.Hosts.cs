using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.App.ViewModels;

public partial class MainWindowViewModel
{
    private readonly HashSet<string> _collapsedHosts = new(StringComparer.OrdinalIgnoreCase);
    private void ToggleHostBranch(string id)
    {
        if (!_collapsedHosts.Add(id)) _collapsedHosts.Remove(id);
        RefreshFromRegistry();
    }
    private void OnHeartbeatRecorded(object? sender, HostHeartbeatEventArgs eventArgs)
    {
        RequestDataSnapshot();
    }

    private void RefreshFromRegistry()
    {
        var selectedId = SelectedHost?.Id;
        var wasApplying = _applyingSnapshot;
        _applyingSnapshot = true;
        try
        {
        Hosts.Clear();
        var hierarchy = HostHierarchy.Build(_registry.GetHosts(), _timeProvider.GetUtcNow());
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in hierarchy)
            if (MatchesFilter(node.Host.Name, node.Host.Id, node.RootCategory))
            {
                matches.Add(node.Host.Id);
                var path = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { node.Host.Id };
                for (var ancestor = node.Parent; ancestor is not null && path.Add(ancestor.Host.Id); ancestor = ancestor.Parent) matches.Add(ancestor.Host.Id);
            }
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parentMatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? previousCategory = null;
        foreach (var node in hierarchy)
        {
            if (node.Parent is { } parent && parentMatched.Contains(parent.Host.Id)) matches.Add(node.Host.Id);
            if (MatchesFilter(node.Host.Name, node.Host.Id, node.RootCategory)) parentMatched.Add(node.Host.Id);
            else if (node.Parent is { } matchedParent && parentMatched.Contains(matchedParent.Host.Id)) parentMatched.Add(node.Host.Id);
            if (node.Parent is { } p && (hidden.Contains(p.Host.Id) || _collapsedHosts.Contains(p.Host.Id))) hidden.Add(node.Host.Id);
            if (!matches.Contains(node.Host.Id) || string.IsNullOrWhiteSpace(ApplicationSearch) && hidden.Contains(node.Host.Id)) continue;
            Hosts.Add(new HostItemViewModel(node.Host, node.Depth == 0 && !string.Equals(previousCategory, node.RootCategory, StringComparison.OrdinalIgnoreCase), node,
                !_collapsedHosts.Contains(node.Host.Id), ToggleHostBranch));
            previousCategory = node.RootCategory;
        }
        if (SelectedManagedService is null)
        {
            var path = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (selectedId is not null && Hosts.All(host => !string.Equals(host.Id, selectedId, StringComparison.OrdinalIgnoreCase)) && path.Add(selectedId))
                selectedId = _registry.GetHost(selectedId)?.ParentId;
            SelectedHost = Hosts.FirstOrDefault(x => string.Equals(x.Id, selectedId, StringComparison.OrdinalIgnoreCase)) ?? Hosts.FirstOrDefault();
        }
        }
        finally { _applyingSnapshot = wasApplying; }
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
    [RelayCommand] private Task StartHostBranch() => SendCommand("start-tree");
    [RelayCommand] private Task StopHostBranch() => SendCommand("stop-tree");
    [RelayCommand] private Task RestartHostBranch() => SendCommand("restart-tree");
}
