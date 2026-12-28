using ServerPanel.Connection;
using ServerPanel.RemoteControl;

namespace ServerPanel.App.Services;

public sealed class PanelControlService : IAsyncDisposable
{
    private readonly ControlJournal _journal;
    private readonly Action<ControlRequest> _execute;
    private readonly HostRegistry? _hosts;
    private readonly Func<ControlRequest, bool>? _authorize;
    private readonly Func<ControlResult, ControlResult>? _confirm;
    private readonly Action<ControlRequest, string, string>? _audit;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _worker;
    public Guid SessionId { get; } = Guid.NewGuid();
    public PanelControlService(ControlJournal journal, Action<ControlRequest> execute, HostRegistry? hosts = null,
        Func<ControlRequest, bool>? authorize = null, Func<ControlResult, ControlResult>? confirm = null,
        Action<ControlRequest, string, string>? audit = null)
    {
        _journal = journal;
        _execute = execute;
        _hosts = hosts;
        _authorize = authorize; _confirm = confirm; _audit = audit;
        if (hosts is not null) hosts.RemoteControlDelivery = TryIssueHost;
        journal.RecoverInterrupted(DateTimeOffset.UtcNow);
        _worker = Task.Run(RunAsync);
    }
    public ControlResult Accept(ControlRequest request, string source = "direct")
    {
        var allowed = _authorize?.Invoke(request) != false;
        if (!allowed && source != "relay") { _audit?.Invoke(request, "denied-proof", source); throw new UnauthorizedAccessException(); }
        var result = _journal.Accept(request, source, DateTimeOffset.UtcNow);
        if (!allowed) result = _journal.Transition(request.RequestId, "Queued", "Rejected", "invalid-proof-or-session", DateTimeOffset.UtcNow) ?? result;
        _audit?.Invoke(request, allowed ? "admitted:" + result.Status : "denied-proof", source);
        return _confirm?.Invoke(result) ?? result;
    }
    public ControlResult? Get(Guid id)
    {
        var result = GetCore(id);
        return result is null ? null : _confirm?.Invoke(result) ?? result;
    }
    private ControlResult? GetCore(Guid id)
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
        if (status is null && result.Status == "HostQueued" && _authorize?.Invoke(request) == false) status = "Rejected";
        if (status is null && result.Status == "HostQueued" && ControlProtocol.IsBranchAction(request.Action) && _hosts?.CanManageBranch(request.ServiceId) != true) status = "Rejected";
        if (status is null && result.Status == "HostIssued" && command?.LeaseExpiresAtUtc <= DateTimeOffset.UtcNow) status = "Indeterminate";
        if (status is null && (request.ExpiresAtUtc <= DateTimeOffset.UtcNow || request.PanelSessionId != SessionId))
            status = result.Status == "HostIssued" ? "Indeterminate" : "Rejected";
        if (status is null) return result;
        var updated = _journal.Transition(id, result.Status, status, "host-" + status.ToLowerInvariant(), DateTimeOffset.UtcNow);
        if (updated is not null) _audit?.Invoke(request, status, "panel-host");
        return updated ?? _journal.Get(id);
    }
    private bool TryIssueHost(string hostId, Models.HostCommand command)
    {
        if (_shutdown.IsCancellationRequested || !Guid.TryParseExact(command.Id[7..], "N", out var id)) return false;
        var result = _journal.Get(id);
        if (result is null || result.Request.TargetKind != "host" || !string.Equals(result.Request.ServiceId, hostId, StringComparison.OrdinalIgnoreCase) ||
            result.Request.PanelSessionId != SessionId || result.Request.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            "session:" + _hosts?.GetHost(hostId)?.SessionId != result.Request.ExpectedRuntimeId) return false;
        if (_authorize?.Invoke(result.Request) == false) return false;
        var issued = result.Status is "Executing" or "HostQueued" &&
            _journal.Transition(id, result.Status, "HostIssued", "issued-once-to-host", DateTimeOffset.UtcNow) is not null;
        if (issued) _audit?.Invoke(result.Request, "HostIssued", "panel-host");
        return issued;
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
                    if (request.PanelSessionId != SessionId || request.ExpiresAtUtc <= now || _authorize?.Invoke(request) == false)
                    {
                        _journal.Transition(request.RequestId, "Queued", request.ExpiresAtUtc <= now ? "Expired" : "Rejected", "session-or-expiry-changed", now);
                        _audit?.Invoke(request, "rejected-before-execution", "panel");
                        continue;
                    }
                    if (_journal.Transition(request.RequestId, "Queued", "Executing", "execution-claimed", now) is null) continue;
                    _audit?.Invoke(request, "Executing", "panel");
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
                            _audit?.Invoke(request, "Succeeded", "panel");
                        }
                    }
                    catch (ControlTargetChangedException)
                    { _journal.Transition(request.RequestId, "Executing", "Rejected", "service-state-changed", DateTimeOffset.UtcNow); _audit?.Invoke(request, "Rejected", "panel"); }
                    catch (Exception)
                    {
                        // A restart may have partially changed the process before failing. Never replay it.
                        _journal.Transition(request.RequestId, "Executing", "Indeterminate", "execution-outcome-unknown", DateTimeOffset.UtcNow);
                        _audit?.Invoke(request, "Indeterminate", "panel");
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
