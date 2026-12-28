namespace ServerPanel.App.Models;

public sealed record HeartbeatRequest(string Name, string? Environment = null, string? Address = null,
    double CpuPercent = 0, double MemoryMb = 0, double RequestsPerMinute = 0,
    double ErrorRatePercent = 0, long UptimeSeconds = 0, string? Version = null, string? Health = null,
    string? Category = null, string? SessionId = null, bool SupportsConsoleInput = false,
    string? ParentId = null, bool SupportsBranchControl = false);

public sealed record HostSnapshot(string Id, string Name, string Environment, string Address,
    double CpuPercent, double MemoryMb, double RequestsPerMinute, double ErrorRatePercent,
    long UptimeSeconds, string Version, string Health, DateTimeOffset LastSeenUtc, string Category = "Other",
    string? SessionId = null, bool SupportsConsoleInput = false,
    string? ParentId = null, bool SupportsBranchControl = false);

public sealed record CommandRequest(string Action, string? Input = null, string? SessionId = null);
public sealed record HostCommand(string Id, string Action, DateTimeOffset CreatedAtUtc,
    string Status = "Pending", DateTimeOffset? LeaseExpiresAtUtc = null, string? LeaseToken = null,
    DateTimeOffset? AcknowledgedAtUtc = null, bool? Succeeded = null, string? Result = null,
    DateTimeOffset? ExpiresAtUtc = null, string? TargetSessionId = null, string? Input = null);
public sealed record CommandAcknowledgement(string LeaseToken, bool Succeeded, string? Result = null,
    string? SessionId = null);
public sealed record HostMessageRequest(string Message, string? Id = null);
public sealed record OutputLineRequest(string Text, string Stream = "stdout");
public sealed record OutputBatchRequest(IReadOnlyList<OutputLineRequest> Lines, string? SessionId = null);
public sealed record OutputLine(long Sequence, string Stream, string Text, DateTimeOffset RecordedAtUtc);
public sealed record HostMessage(string Id, string HostId, string Message, DateTimeOffset CreatedAtUtc,
    string? CommandId = null);
public sealed record ManagedServiceProfile(string Id, string Name, string ExecutablePath,
    string Arguments, string WorkingDirectory, DateTimeOffset CreatedAtUtc,
    int? ProcessId = null, DateTimeOffset? ProcessStartedUtc = null, string Category = "Other",
    bool AutoRestart = false, int MaxRestartAttempts = 3, string HealthCheckUrl = "",
    bool ForceStop = false, int StopTimeoutSeconds = 3,
    IReadOnlyList<ServiceEnvironmentVariable>? EnvironmentVariables = null, bool StartAtLogin = false, bool ConsoleInputEnabled = false);
public sealed record ServiceEnvironmentVariable(string Name, string Value = "", string? SourceVariable = null);
public sealed record ManagedServiceSnapshot(ManagedServiceProfile Profile, bool IsRunning, int? ProcessId,
    string Status, string? LastExit, bool CanWriteInput = false);
public sealed record ManagedServiceEvent(string Id, string ServiceId, string Kind, string Message,
    DateTimeOffset CreatedAtUtc);
public sealed record PanelSummary(int TotalHosts, int OnlineHosts, double RequestsPerMinute, double AverageCpuPercent);

public sealed record HeartbeatSample(
    double CpuPercent,
    double MemoryMb,
    double RequestsPerMinute,
    double ErrorRatePercent,
    string Health,
    DateTimeOffset RecordedAtUtc);

public sealed record StorageInfo(
    string Provider,
    string DatabasePath,
    int RetentionDays,
    int StoredHeartbeatSamples,
    int PendingCommands);

public sealed class HostHeartbeatEventArgs(HostSnapshot host) : EventArgs
{
    public HostSnapshot Host { get; } = host;
}
