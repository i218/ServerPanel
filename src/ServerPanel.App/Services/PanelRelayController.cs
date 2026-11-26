using ServerPanel.Connection;
using ServerPanel.Security;

namespace ServerPanel.App.Services;

/// <summary>Independent of the optional direct reader API. Configuration is never serialized.</summary>
public sealed class PanelRelayController : IAsyncDisposable
{
    private readonly PanelRelayConnector[] _connectors;
    private PanelRelayController(PanelRelayConnector[] connectors) => _connectors = connectors;
    public IReadOnlyList<RelayConnectionState> States => _connectors.Select(connector => connector.State).ToArray();
    public void Start() { foreach (var connector in _connectors) connector.Start(); }
    public void Stop() { foreach (var connector in _connectors) connector.Stop(); }
    public async ValueTask DisposeAsync()
    {
        Stop();
        await Task.WhenAll(_connectors.Select(connector => connector.DisposeAsync().AsTask())).ConfigureAwait(false);
    }
    public static PanelRelayController? FromEnvironment(HostRegistry registry, ManagedServiceManager services, PanelControlService? control = null, AccountAuthority? accounts = null)
    {
        var urls = Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_URLS");
        if (string.IsNullOrWhiteSpace(urls)) return null;
        if (!Guid.TryParse(Environment.GetEnvironmentVariable("SERVERPANEL_INSTANCE_ID"), out var instanceId) || instanceId == Guid.Empty)
            throw new InvalidOperationException("A stable SERVERPANEL_INSTANCE_ID is required for relay publishing.");
        var token = Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_AGENT_TOKEN") ?? "";
        _ = new BearerKey(token);
        if (token == Environment.GetEnvironmentVariable("SERVERPANEL_REMOTE_READ_TOKEN") || token == Environment.GetEnvironmentVariable("SERVERPANEL_CONTROL_TOKEN"))
            throw new InvalidOperationException("Relay agent and direct reader keys must be separate.");
        var addresses = urls.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (addresses.Length is < 1 or > 8 || addresses.Distinct().Count() != addresses.Length)
            throw new InvalidOperationException("Configure 1–8 distinct trusted relay origins.");
        var allowHttp = Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_ALLOW_PRIVATE_HTTP") == "true";
        var endpoints = addresses.Select(address => new PanelEndpoint(new Uri(address), ConnectionRoute.Relay, allowHttp)).ToArray();
        foreach (var endpoint in endpoints) PanelConnectionClient.ValidateEndpoint(endpoint);
        var source = new PanelSnapshotSource(instanceId, registry, services, control, accounts);
        return new(endpoints.Select(endpoint => new PanelRelayConnector(endpoint, instanceId, token,
            cancellation => Task.Run(() => { cancellation.ThrowIfCancellationRequested(); return (source.Info(), source.Capture()); }, cancellation),
            acceptControl: control is null ? null : command => control.Accept(command, "relay"), getControl: control is null ? null : control.Get,
            accountHandler: accounts is null ? null : operation => accounts.Handle(operation, "relay"))).ToArray());
    }
}
