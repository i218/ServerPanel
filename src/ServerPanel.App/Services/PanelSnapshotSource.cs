using ServerPanel.Connection;
using ServerPanel.Security;

namespace ServerPanel.App.Services;

public sealed class PanelSnapshotSource(Guid instanceId, HostRegistry registry, ManagedServiceManager? services, PanelControlService? control = null, AccountAuthority? accounts = null)
{
    public PanelInfo Info() => new(1, instanceId,
        typeof(PanelSnapshotSource).Assembly.GetName().Version?.ToString(3) ?? "unknown",
        control is null ? ["snapshot"] : ["snapshot", "service-control"], control?.SessionId);
    public PanelSnapshot Capture()
    {
        var snapshot = new PanelSnapshot(instanceId, DateTimeOffset.UtcNow,
        registry.GetHosts().Select(host => new PanelHost(host.Id, host.Name, host.Category, host.Health,
            host.LastSeenUtc, host.CpuPercent, host.MemoryMb, host.RequestsPerMinute,
            host.ErrorRatePercent, host.UptimeSeconds, control is not null && host.SessionId is not null ? "session:" + host.SessionId : null, host.ParentId, host.SupportsBranchControl)).ToArray(),
        services?.GetServices().Select(service => new PanelService(service.Profile.Id, service.Profile.Name,
            service.Profile.Category, service.IsRunning, control is null ? null : ManagedServiceManager.ControlRuntimeId(service))).ToArray() ?? [], control?.SessionId, accounts?.ExportDirectory());
        return accounts?.ConfirmSnapshot(snapshot) ?? snapshot;
    }
}
