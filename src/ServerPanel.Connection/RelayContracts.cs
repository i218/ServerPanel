namespace ServerPanel.Connection;

public sealed record RelaySession(Guid InstanceId, Guid SessionId);
public sealed record RelayUpdate(Guid InstanceId, Guid SessionId, long Sequence, PanelInfo Info, PanelSnapshot Snapshot);
