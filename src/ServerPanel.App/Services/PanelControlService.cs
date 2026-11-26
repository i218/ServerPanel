using ServerPanel.Connection;
using ServerPanel.RemoteControl;

namespace ServerPanel.App.Services;

public sealed class PanelControlService : IAsyncDisposable
{
    private readonly ControlJournal _journal;
    private readonly Action<ControlRequest> _execute;
    private readonly HostRegistry? _hosts;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    public Guid SessionId { get; } = Guid.NewGuid();
    public PanelControlService(ControlJournal journal, Action<ControlRequest> execute, HostRegistry? hosts = null)
    {
        _journal = journal;
        _execute = execute;
        _hosts = hosts;
        if (hosts is not null) hosts.RemoteControlDelivery = TryIssueHost;
        journal.RecoverInterrupted(DateTimeOffset.UtcNow);
        _worker = Task.Run(RunAsync);
    }
    public ControlResult Accept(ControlRequest request, string source = "direct") => _journal.Accept(request, source, DateTimeOffset.UtcNow);
    public ControlResult? Get(Guid id)
    {
        var result = _journal.Get(id);
        if (result is null || result.Status is not ("HostQueued" or "HostIssued")) return result;
        var request = result.Request;
        var command = _hosts?.GetCommandHistory(request.ServiceId, 500).FirstOrDefault(command => command.Id == "remote-" + id.ToString("N"));
        var status = command?.Status switch
        {
            "Acknowledged" => "Succeeded",
            "Failed" => "Failed",
            "Expired" => result.Status == "HostIssued" ? "Indeterminate" : "Expired",
            "Cancelled" => result.Status == "HostIssued" ? "Indeterminate" : "Rejected",
            _ => (string?)null
        };
        if (status is null && result.Status == "HostIssued" && command?.LeaseExpiresAtUtc <= DateTimeOffset.UtcNow) status = "Indeterminate";
        if (status is null && (request.ExpiresAtUtc <= DateTimeOffset.UtcNow || request.PanelSessionId != SessionId))
            status = result.Status == "HostIssued" ? "Indeterminate" : "Rejected";
        return status is null ? result : _journal.Transition(id, result.Status, status, "host-" + status.ToLowerInvariant(), DateTimeOffset.UtcNow) ?? _journal.Get(id);
    }
    private bool TryIssueHost(string hostId, Models.HostCommand command)
    {
        if (_shutdown.IsCancellationRequested || !Guid.TryParseExact(command.Id[7..], "N", out var id)) return false;
        var result = _journal.Get(id);
        if (result is null || result.Request.TargetKind != "host" || !string.Equals(result.Request.ServiceId, hostId, StringComparison.OrdinalIgnoreCase) ||
            result.Request.PanelSessionId != SessionId || result.Request.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            "session:" + _hosts?.GetHost(hostId)?.SessionId != result.Request.ExpectedRuntimeId) return false;
        return result.Status is "Executing" or "HostQueued" &&
            _journal.Transition(id, result.Status, "HostIssued", "issued-once-to-host", DateTimeOffset.UtcNow) is not null;
    }
    private async Task RunAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                foreach (var result in _journal.Pending())
                {
                    if (_shutdown.IsCancellationRequested) return;
                    var request = result.Request;
                    if (result.Status is "HostQueued" or "HostIssued") { Get(request.RequestId); continue; }
                    var now = DateTimeOffset.UtcNow;
                    if (request.PanelSessionId != SessionId || request.ExpiresAtUtc <= now)
                    {
                        _journal.Transition(request.RequestId, "Queued", request.ExpiresAtUtc <= now ? "Expired" : "Rejected", "session-or-expiry-changed", now);
                        continue;
                    }
                    if (_journal.Transition(request.RequestId, "Queued", "Executing", "execution-claimed", now) is null) continue;
                    try
                    {
                        if (request.TargetKind == "host")
                        {
                            if (_hosts is null) throw new ControlTargetChangedException();
                            _hosts.EnqueueRemoteControl(request);
                            _journal.Transition(request.RequestId, "Executing", "HostQueued", "awaiting-host-delivery", DateTimeOffset.UtcNow);
                        }
                        else
                        {
                            _execute(request);
                            _journal.Transition(request.RequestId, "Executing", "Succeeded", "completed", DateTimeOffset.UtcNow);
                        }
                    }
                    catch (ControlTargetChangedException)
                    { _journal.Transition(request.RequestId, "Executing", "Rejected", "service-state-changed", DateTimeOffset.UtcNow); }
                    catch (Exception)
                    {
                        // A restart may have partially changed the process before failing. Never replay it.
                        _journal.Transition(request.RequestId, "Executing", "Indeterminate", "execution-outcome-unknown", DateTimeOffset.UtcNow);
                    }
                }
                await Task.Delay(100, _shutdown.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
    }
    public void Stop() => _shutdown.Cancel();
    public async ValueTask DisposeAsync() { Stop(); await _worker.ConfigureAwait(false); }
}
public sealed class ControlTargetChangedException : Exception;
