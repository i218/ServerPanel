using ServerPanel.Connection;

namespace ServerPanel.App.Services;

public sealed class PanelSnapshotSource(Guid instanceId, HostRegistry registry, ManagedServiceManager? services)
{
    public PanelInfo Info() => new(1, instanceId,
        typeof(PanelSnapshotSource).Assembly.GetName().Version?.ToString(3) ?? "unknown", ["snapshot"]);
    public PanelSnapshot Capture() => new(instanceId, DateTimeOffset.UtcNow,
        registry.GetHosts().Select(host => new PanelHost(host.Id, host.Name, host.Category, host.Health,
            host.LastSeenUtc, host.CpuPercent, host.MemoryMb, host.RequestsPerMinute,
            host.ErrorRatePercent, host.UptimeSeconds)).ToArray(),
        services?.GetServices().Select(service => new PanelService(service.Profile.Id, service.Profile.Name,
            service.Profile.Category, service.IsRunning)).ToArray() ?? []);
}
