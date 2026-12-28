namespace ServerPanel.Connection;

public sealed record ControlRequest(Guid RequestId, Guid InstanceId, Guid PanelSessionId,
    string ServiceId, string Action, string ExpectedRuntimeId, DateTimeOffset ExpiresAtUtc, string TargetKind = "service", CommandProof? Proof = null);
public sealed record ControlResult(ControlRequest Request, string Status, string Code, DateTimeOffset UpdatedAtUtc, string? Confirmation = null);
public sealed record RelayControlExchange(Guid InstanceId, Guid SessionId, ControlResult[] Results);
public sealed record RelayControlReply(ControlRequest[] Requests);

public static class ControlProtocol
{
    public static bool IsBranchAction(string action) => action is "start-tree" or "stop-tree" or "restart-tree";
    public static bool Terminal(string status) => status is "Succeeded" or "Failed" or "Rejected" or "Expired" or "Indeterminate";
    public static bool Valid(ControlRequest? request) => request is not null && request.RequestId != Guid.Empty &&
        request.InstanceId != Guid.Empty && request.PanelSessionId != Guid.Empty &&
        request.ServiceId is { Length: > 0 and <= 128 } && !request.ServiceId.Contains('\0') &&
        request.ExpectedRuntimeId is { Length: > 0 and <= 128 } && !request.ExpectedRuntimeId.Contains('\0') &&
        (request.Action is "start" or "stop" or "restart" || request.TargetKind == "host" && IsBranchAction(request.Action)) &&
        request.TargetKind is "service" or "host" && request.ExpiresAtUtc != default;
}
