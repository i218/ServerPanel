using ServerPanel.Connection;

namespace ServerPanel.Relay;

public sealed class RelayOptions
{
    public Guid InstanceId { get; }
    public BearerKey AgentKey { get; }
    public BearerKey ReaderKey { get; }
    public IReadOnlyList<string> Origins { get; }
    public TimeSpan Freshness { get; } = TimeSpan.FromSeconds(30);
    public RelayOptions(Guid instanceId, string agentToken, string readerToken, params string[] origins)
    {
        if (instanceId == Guid.Empty || agentToken == readerToken)
            throw new ArgumentException("A panel UUID and separate agent/reader keys are required.");
        foreach (var origin in origins)
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.GetLeftPart(UriPartial.Authority) != origin || uri.UserInfo.Length != 0)
                throw new ArgumentException("Use exact HTTPS origins without paths or trailing slashes.");
        InstanceId = instanceId;
        AgentKey = new(agentToken);
        ReaderKey = new(readerToken);
        Origins = Array.AsReadOnly(origins.Distinct().ToArray());
    }
    public static RelayOptions FromEnvironment()
    {
        if (!Guid.TryParse(Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_INSTANCE_ID"), out var instanceId))
            throw new InvalidOperationException("SERVERPANEL_RELAY_INSTANCE_ID is required.");
        return new(instanceId,
            Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_AGENT_TOKEN") ?? "",
            Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_READ_TOKEN") ?? "",
            (Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_WEB_ORIGINS") ?? "")
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }
}
