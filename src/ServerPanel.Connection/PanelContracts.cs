namespace ServerPanel.Connection;

// Platform-neutral wire types: no Avalonia, Windows paths, launch arguments or credentials.
public sealed record PanelInfo(int ProtocolVersion, Guid InstanceId, string Version, string[] Capabilities, Guid? ControlSessionId = null);
public sealed record PanelHost(string Id, string Name, string Category, string Health,
    DateTimeOffset LastSeenUtc, double CpuPercent, double MemoryMb, double RequestsPerMinute,
    double ErrorRatePercent, long UptimeSeconds, string? RuntimeId = null, string? ParentId = null, bool SupportsBranchControl = false);
public sealed record PanelService(string Id, string Name, string Category, bool IsRunning, string? RuntimeId = null);
public sealed record PanelSnapshot(Guid InstanceId, DateTimeOffset CapturedAtUtc,
    PanelHost[] Hosts, PanelService[] Services, Guid? ControlSessionId = null, string? SessionDirectory = null, string? Signature = null);

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ConnectionRoute>))]
public enum ConnectionRoute { Direct, Vpn, Relay }

public sealed record PanelEndpoint(Uri Address, ConnectionRoute Route = ConnectionRoute.Direct,
    bool AllowPrivateHttp = false);
public sealed record PanelConnectionProfile(Guid InstanceId, IReadOnlyList<PanelEndpoint> Endpoints);
