using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed record PanelUiQuery(string? HostId, string? ServiceId, bool ReadOutput,
    DateTimeOffset? From, DateTimeOffset? To, bool OutputOnly = false);

/// <summary>Database/process reads gathered by a worker, never by the render/input thread.</summary>
public sealed record PanelUiSnapshot(StorageInfo Storage, IReadOnlyList<ManagedServiceSnapshot> Services,
    IReadOnlyList<ManagedServiceEvent> Events, IReadOnlyList<ManagedServiceEvent> ServiceEvents,
    IReadOnlyList<HostMessage> Messages, IReadOnlyList<HostMessage> SelectedMessages,
    IReadOnlyList<HostCommand> Commands, IReadOnlyList<HeartbeatSample> History,
    IReadOnlyList<OutputLine> Output, PanelUiQuery Query)
{
    public static PanelUiSnapshot Read(HostRegistry registry, ManagedServiceManager manager, PanelUiQuery query,
        PanelUiSnapshot? previous = null)
    {
        IReadOnlyList<OutputLine> ReadOutput() => !query.ReadOutput ? [] : query.HostId is not null ? registry.GetOutput(query.HostId)
            : query.ServiceId is not null ? manager.GetOutput(query.ServiceId) : [];
        if (query.OutputOnly && previous is not null)
            return previous with { Output = ReadOutput(), Query = query };
        var services = manager.GetServices();
        return new PanelUiSnapshot(registry.GetStorageInfo(), services,
            manager.GetAllEvents(100, query.From, query.To),
            query.ServiceId is null ? [] : manager.GetEvents(query.ServiceId, 20, query.From, query.To),
            registry.GetMessages(limit: 500), query.HostId is null ? [] : registry.GetMessages(query.HostId, 20),
            query.HostId is null ? [] : registry.GetCommandHistory(query.HostId, 20),
            query.HostId is null ? [] : registry.GetHeartbeatHistory(query.HostId, 36),
            ReadOutput(), query);
    }
}
