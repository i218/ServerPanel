using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.Connection;
using ServerPanel.Relay;

namespace ServerPanel.Tests;

public sealed class RelayTests
{
    private const string Agent = "abcdefghijklmnopqrstuvwxyz0123456789_AGENT_123";
    private const string Reader = "abcdefghijklmnopqrstuvwxyz0123456789_READER_123";
    private static readonly Guid Identity = Guid.Parse("d878b5e1-4622-4cff-92a3-3863bb9ed966");
    private static RelayOptions Options() => new(Identity, Agent, Reader, "https://panel.example.com");
    private static RelayUpdate Update(Guid session, long sequence = 1) => new(Identity, session, sequence,
        new(1, Identity, "test", ["snapshot"]), new(Identity, DateTimeOffset.UtcNow, [], []));

    [Fact]
    public void SessionFencingDuplicateReplayAndFreshness()
    {
        var clock = new Clock();
        var state = new RelayState(Options(), clock);
        var session = Guid.NewGuid();
        var update = Update(session);
        Assert.Equal(RelayAcceptance.RegistrationLost, state.Publish(update));
        Assert.Equal(RelayAcceptance.Accepted, state.Register(new(Identity, session)));
        Assert.Null(state.Read());
        Assert.Equal(RelayAcceptance.Accepted, state.Publish(update));
        Assert.Equal(RelayAcceptance.Conflict, state.Register(new(Identity, Guid.NewGuid())));
        clock.Advance(20);
        Assert.Equal(RelayAcceptance.Accepted, state.Publish(update));
        Assert.Equal(RelayAcceptance.Conflict, state.Publish(update with { Info = update.Info with { Version = "changed" } }));
        Assert.Equal(RelayAcceptance.Invalid, state.Publish(update with { Sequence = 0 }));
        clock.Advance(11);
        Assert.Null(state.Read()); // Replaying the same packet did not renew freshness.
        Assert.Equal(RelayAcceptance.RegistrationLost, state.Publish(update with { Sequence = 2 }));
        var next = Guid.NewGuid();
        Assert.Equal(RelayAcceptance.Accepted, state.Register(new(Identity, next)));
        Assert.Equal(RelayAcceptance.Conflict, state.Publish(update));
        Assert.Equal(RelayAcceptance.Accepted, state.Publish(Update(next, 2)));
        Assert.Equal(RelayAcceptance.Conflict, state.Publish(Update(next, 1)));
        Assert.NotNull(state.Read());
        Assert.Equal(RelayAcceptance.Conflict, state.Disconnect(new(Identity, session)));
        Assert.NotNull(state.Read());
        Assert.Equal(RelayAcceptance.Accepted, state.Disconnect(new(Identity, next)));
        Assert.Null(state.Read());
        Assert.Equal(RelayAcceptance.Accepted, state.Register(new(Identity, Guid.NewGuid())));
    }

    [Fact]
    public void InvalidIdentityCapabilitiesAndMutablePayloadAreIsolated()
    {
        var state = new RelayState(Options());
        var session = Guid.NewGuid();
        state.Register(new(Identity, session));
        var update = Update(session) with
        {
            Snapshot = new(Identity, DateTimeOffset.UtcNow,
            [new("host", "Bot", "Bots", "Healthy", DateTimeOffset.UtcNow, 1, 2, 3, 0, 4)], [])
        };
        Assert.Equal(RelayAcceptance.Invalid, state.Publish(update with { InstanceId = Guid.NewGuid() }));
        Assert.Equal(RelayAcceptance.Invalid, state.Publish(update with { Info = update.Info with { Capabilities = ["commands"] } }));
        Assert.Equal(RelayAcceptance.Accepted, state.Publish(update));
        update.Snapshot.Hosts[0] = update.Snapshot.Hosts[0] with { Name = "changed outside relay" };
        Assert.Equal("Bot", Assert.Single(state.Read()!.Snapshot.Hosts).Name);
        var read = state.Read()!;
        read.Snapshot.Hosts[0] = read.Snapshot.Hosts[0] with { Name = "changed by reader" };
        Assert.Equal("Bot", Assert.Single(state.Read()!.Snapshot.Hosts).Name);
    }

    [Fact]
    public async Task HttpRelaySeparatesScopesAndServesExistingReaderClient()
    {
        await using var relay = RelayHost.Build(Options(), "http://127.0.0.1:0");
        await relay.StartAsync();
        var origin = new Uri(relay.Urls.Single());
        using var http = new HttpClient { BaseAddress = origin };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/panel/info")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Reader);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/api/v1/panel/info")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/v1/relay/session", new RelaySession(Identity, Guid.NewGuid()))).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Agent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/panel/snapshot")).StatusCode);
        var session = Guid.NewGuid();
        (await http.PostAsJsonAsync("/api/v1/relay/session", new RelaySession(Identity, session))).EnsureSuccessStatusCode();
        (await http.PostAsJsonAsync("/api/v1/relay/snapshots", Update(session))).EnsureSuccessStatusCode();
        using var client = new PanelConnectionClient(new(Identity, [new(origin, ConnectionRoute.Relay, true)]), () => Reader);
        Assert.Equal(Identity, (await client.GetSnapshotAsync()).InstanceId);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Reader);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/hosts")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsJsonAsync("/api/v1/panel/snapshot", new { })).StatusCode);
        using var cors = new HttpRequestMessage(HttpMethod.Options, "/api/v1/panel/snapshot");
        cors.Headers.Add("Origin", "https://panel.example.com");
        cors.Headers.Add("Access-Control-Request-Method", "GET");
        cors.Headers.Add("Access-Control-Request-Headers", "Authorization");
        using var preflight = await http.SendAsync(cors);
        Assert.Equal("https://panel.example.com", Assert.Single(preflight.Headers.GetValues("Access-Control-Allow-Origin")));
        http.DefaultRequestHeaders.Add("Origin", "https://wrong.example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/panel/snapshot")).StatusCode);
        await relay.StopAsync();
    }

    [Fact]
    public async Task RealOutboundConnectorPublishesSanitizedStateAndShutsDown()
    {
        await using var relay = RelayHost.Build(Options(), "http://127.0.0.1:0");
        await relay.StartAsync();
        var origin = new Uri(relay.Urls.Single());
        var registry = new HostRegistry();
        registry.RecordHeartbeat("bot", new("Telegram bot", Address: "secret-internal-address"));
        var source = new PanelSnapshotSource(Identity, registry, null);
        await using var publisher = new PanelRelayConnector(new(origin, ConnectionRoute.Relay, true), Identity, Agent,
            _ => Task.FromResult((source.Info(), source.Capture())), interval: TimeSpan.FromMilliseconds(50));
        publisher.Start();
        publisher.Start(); // Does not create another session or worker.
        await WaitUntil(() => publisher.State == RelayConnectionState.Online);
        using var client = new PanelConnectionClient(new(Identity, [new(origin, ConnectionRoute.Relay, true)]), () => Reader);
        var snapshot = await client.GetSnapshotAsync();
        Assert.Equal("Telegram bot", Assert.Single(snapshot.Hosts).Name);
        Assert.DoesNotContain("secret-internal-address", JsonSerializer.Serialize(snapshot));
        await publisher.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(RelayConnectionState.Stopped, publisher.State);
        await relay.StopAsync();
    }

    [Fact]
    public async Task ConnectorReconnectsAfterRelayRestartWithoutReplayingOldState()
    {
        var state = new RelayState(Options());
        var captures = 0;
        var registrations = 0;
        using var handler = new Handler(async (request, cancellation) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("session"))
            {
                registrations++;
                var session = (await request.Content!.ReadFromJsonAsync<RelaySession>(cancellation))!;
                state.Register(session);
                return new(HttpStatusCode.NoContent);
            }
            var update = (await request.Content!.ReadFromJsonAsync<RelayUpdate>(cancellation))!;
            if (captures == 1)
            {
                state = new RelayState(Options()); // Accepted packet, lost ACK, relay restart.
                return new(HttpStatusCode.ServiceUnavailable);
            }
            return new(state.Publish(update) == RelayAcceptance.RegistrationLost ? HttpStatusCode.Gone : HttpStatusCode.NoContent);
        });
        await using var connector = new PanelRelayConnector(new(new Uri("https://relay.example.com"), ConnectionRoute.Relay), Identity, Agent,
            _ =>
            {
                captures++; return Task.FromResult((new PanelInfo(1, Identity, "test", ["snapshot"]),
                new PanelSnapshot(Identity, DateTimeOffset.UtcNow, [], [])));
            }, handler, TimeSpan.FromMilliseconds(50));
        connector.Start();
        await WaitUntil(() => connector.State == RelayConnectionState.Online);
        Assert.True(captures >= 2);
        Assert.True(registrations >= 2);
        Assert.NotNull(state.Read());
    }

    [Fact]
    public async Task StaleRelayReturns503AndReaderFallsBackToDirectPanel()
    {
        var clock = new Clock();
        var state = new RelayState(Options(), clock);
        var session = Guid.NewGuid();
        state.Register(new(Identity, session));
        state.Publish(Update(session));
        clock.Advance(31);
        await using var relay = RelayHost.Build(Options(), "http://127.0.0.1:0", state);
        await relay.StartAsync();
        var registry = new HostRegistry();
        registry.RecordHeartbeat("direct", new("Direct panel"));
        await using var panel = new PanelApiServer(registry, 0, new PanelRemoteOptions(Identity, Reader));
        await panel.StartAsync();
        using var reader = new PanelConnectionClient(new(Identity,
            [new(new Uri(relay.Urls.Single()), ConnectionRoute.Relay, true),
             new(new Uri(panel.ListeningAddress!), ConnectionRoute.Direct, true)]), () => Reader);
        Assert.Equal("Direct panel", Assert.Single((await reader.GetSnapshotAsync()).Hosts).Name);
        await relay.StopAsync();
    }

    [Fact]
    public async Task ConnectorDisposalCancelsAnInFlightNetworkRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connector = new PanelRelayConnector(new(new Uri("https://relay.example.com")), Identity, Agent,
            _ => throw new Exception("No capture"), new Handler(async (_, cancellation) =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.Infinite, cancellation);
                return new(HttpStatusCode.NoContent);
            }));
        connector.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await connector.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await connector.DisposeAsync();
        Assert.Equal(RelayConnectionState.Stopped, connector.State);
    }

    [Fact]
    public async Task RelayRejectsMalformedOversizedAndExcessiveAgentTraffic()
    {
        await using var relay = RelayHost.Build(Options(), "http://127.0.0.1:0");
        await relay.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(relay.Urls.Single()) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", Agent);
        using var invalid = await http.PostAsync("/api/v1/relay/snapshots", new StringContent("null", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var oversizedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/relay/snapshots")
        {
            Content = new StringContent(new string('x', 2 * 1024 * 1024 + 1), Encoding.UTF8, "application/json")
        };
        // Let the server reject the advertised size before the client uploads the body.
        oversizedRequest.Headers.ExpectContinue = true;
        using var oversized = await http.SendAsync(oversizedRequest);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        var session = new RelaySession(Identity, Guid.NewGuid());
        var limited = false;
        for (var i = 0; i < 61; i++)
        {
            using var response = await http.PostAsJsonAsync("/api/v1/relay/session", session);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) { limited = true; break; }
            response.EnsureSuccessStatusCode();
        }
        Assert.True(limited);
        await relay.StopAsync();
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(302)]
    public async Task ConnectorStopsOnAuthenticationConflictAndRedirect(int status)
    {
        var calls = 0;
        await using var connector = new PanelRelayConnector(new(new Uri("https://relay.example.com")), Identity, Agent,
            _ => throw new Exception("Should not capture before registration"), new Handler((_, _) =>
            { calls++; return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)); }));
        connector.Start();
        await WaitUntil(() => connector.State == RelayConnectionState.Rejected);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConflictingStartupWaitsForOldSessionInsteadOfOverwritingIt()
    {
        var registrations = 0;
        var released = false;
        await using var connector = new PanelRelayConnector(new(new Uri("https://relay.example.com")), Identity, Agent,
            _ => Task.FromResult((new PanelInfo(1, Identity, "test", ["snapshot"]),
                new PanelSnapshot(Identity, DateTimeOffset.UtcNow, [], []))), new Handler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("session") && ++registrations == 1)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
                if (request.RequestUri.AbsolutePath.EndsWith("disconnect")) released = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }));
        connector.Start();
        await WaitUntil(() => connector.State == RelayConnectionState.Online);
        Assert.Equal(2, registrations);
        await connector.DisposeAsync();
        Assert.True(released);
    }

    [Fact]
    public void ListenAndCredentialConfigurationFailClosed()
    {
        Assert.Throws<ArgumentException>(() => new RelayOptions(Identity, Agent, Agent));
        Assert.Throws<ArgumentException>(() => Program.ValidateListenUrl("", false));
        Assert.Throws<ArgumentException>(() => Program.ValidateListenUrl("http://0.0.0.0:12345", false));
        Program.ValidateListenUrl("http://127.0.0.1:0", false);
        Program.ValidateListenUrl("http://0.0.0.0:12345", true);
        Assert.DoesNotContain(Agent, Options().ToString());
    }

    private static async Task WaitUntil(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        while (!ready()) await Task.Delay(10, deadline.Token);
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
}
