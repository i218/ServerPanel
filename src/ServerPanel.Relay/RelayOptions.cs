using ServerPanel.Connection;
using ServerPanel.Security;

namespace ServerPanel.Relay;

public sealed class RelayOptions
{
    public Guid InstanceId { get; }
    public BearerKey AgentKey { get; }
    public BearerKey ReaderKey { get; }
    public IReadOnlyList<string> Origins { get; }
    public TimeSpan Freshness { get; } = TimeSpan.FromSeconds(30);
    public BearerKey? ControlKey { get; }
    public string? ControlDatabase { get; }
    public string? AccountIssuerPublicKey { get; }
    public bool ControlEnabled => ControlKey is not null || AccountIssuerPublicKey is not null;
    public RelayOptions(Guid instanceId, string agentToken, string readerToken, params string[] origins)
        : this(instanceId, agentToken, readerToken, origins, null, null) { }
    public RelayOptions(Guid instanceId, string agentToken, string readerToken, string[] origins, string? controlToken, string? controlDatabase, string? accountIssuerPublicKey = null)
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
        if (accountIssuerPublicKey is not null)
        {
            using var issuer = AccountCrypto.OpenPublicKey(accountIssuerPublicKey);
            AccountIssuerPublicKey = AccountCrypto.PublicKey(issuer);
            if (!Path.IsPathFullyQualified(controlDatabase ?? "")) throw new ArgumentException("Persistent control database required for accounts.");
            SecurityStorage.PreparePrivateDirectory(Path.GetDirectoryName(controlDatabase!)!);
            ControlDatabase = controlDatabase;
        }
        if (controlToken is not null)
        {
            if (controlToken == agentToken || controlToken == readerToken || !Path.IsPathFullyQualified(controlDatabase ?? ""))
                throw new ArgumentException("Use a distinct control key and an absolute persistent control database path.");
            ControlKey = new(controlToken);
            ControlDatabase = controlDatabase;
        }
    }
    public static RelayOptions FromEnvironment()
    {
        if (!Guid.TryParse(Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_INSTANCE_ID"), out var instanceId))
            throw new InvalidOperationException("SERVERPANEL_RELAY_INSTANCE_ID is required.");
        var origins = (Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_WEB_ORIGINS") ?? "")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return new(instanceId,
            Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_AGENT_TOKEN") ?? "",
            Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_READ_TOKEN") ?? (Environment.GetEnvironmentVariable("SERVERPANEL_ACCOUNT_ISSUER_PUBLIC_KEY") is not null ? AccountCrypto.Secret() : ""),
            origins, Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_CONTROL_TOKEN"),
            Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_CONTROL_DATABASE"),
            Environment.GetEnvironmentVariable("SERVERPANEL_ACCOUNT_ISSUER_PUBLIC_KEY"));
    }
}
