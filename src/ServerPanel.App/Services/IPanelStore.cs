using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public interface IPanelStore : IDisposable
{
    string DatabasePath { get; }
    int RetentionDays { get; }

    IReadOnlyList<HostSnapshot> LoadHosts();
    void SaveHeartbeat(HostSnapshot snapshot);
    void EnqueueCommand(string hostId, HostCommand command);
    IReadOnlyList<HostCommand> LeaseCommands(string hostId, TimeSpan leaseDuration, string? sessionId = null);
    bool AcknowledgeCommand(string hostId, string commandId, CommandAcknowledgement acknowledgement);
    IReadOnlyList<HostCommand> GetCommandHistory(string hostId, int limit);
    HostMessage SaveHostMessage(HostMessage message);
    IReadOnlyList<HostMessage> GetHostMessages(string? hostId, int limit);
    void AppendOutput(string kind, string id, IReadOnlyList<OutputLineRequest> lines);
    IReadOnlyList<OutputLine> GetOutput(string kind, string id, int limit = 500);
    IReadOnlyList<ManagedServiceProfile> LoadManagedServices();
    void SaveManagedService(ManagedServiceProfile service);
    void DeleteManagedService(string id);
    void AddManagedServiceEvent(ManagedServiceEvent serviceEvent);
    IReadOnlyList<ManagedServiceEvent> GetManagedServiceEvents(string? serviceId, int limit,
        DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null);
    IReadOnlyList<HeartbeatSample> GetHeartbeatHistory(string hostId, int limit);
    StorageInfo GetStorageInfo();
}
