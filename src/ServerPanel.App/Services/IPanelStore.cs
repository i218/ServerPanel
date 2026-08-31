using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public interface IPanelStore : IDisposable
{
    string DatabasePath { get; }
    int RetentionDays { get; }

    IReadOnlyList<HostSnapshot> LoadHosts();
    void SaveHeartbeat(HostSnapshot snapshot);
    void EnqueueCommand(string hostId, HostCommand command);
    IReadOnlyList<HostCommand> DequeueCommands(string hostId);
    IReadOnlyList<HeartbeatSample> GetHeartbeatHistory(string hostId, int limit);
    StorageInfo GetStorageInfo();
}
