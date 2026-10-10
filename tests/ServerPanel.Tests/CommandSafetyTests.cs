using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class CommandSafetyTests
{
    private static readonly string SessionA = Guid.NewGuid().ToString("N");
    private static readonly string SessionB = Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PendingCommandsExpireExactlyAtSixtySeconds(bool persistent) => Run(persistent, (registry, clock, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        var command = registry.EnqueueCommand("host", "stop");
        Assert.Equal(clock.GetUtcNow().AddSeconds(60), command.ExpiresAtUtc);
        clock.Advance(TimeSpan.FromMilliseconds(59999));
        Assert.Equal("Pending", Assert.Single(registry.GetCommandHistory("host")).Status);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Empty(registry.LeaseCommands("host"));
        Assert.Equal("Expired", Assert.Single(registry.GetCommandHistory("host")).Status);
        Assert.Equal(0, registry.GetStorageInfo().PendingCommands);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnActiveLeaseCanAckPastValidityButCannotBeRedelivered(bool persistent) => Run(persistent, (registry, clock, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.EnqueueCommand("host", "stop");
        registry.EnqueueCommand("host", "restart");
        clock.Advance(TimeSpan.FromSeconds(59));
        var leases = registry.LeaseCommands("host");
        Assert.Equal(2, leases.Count);
        clock.Advance(TimeSpan.FromSeconds(2));
        var stop = leases.Single(command => command.Action == "stop");
        Assert.True(registry.AcknowledgeCommand("host", stop.Id, new CommandAcknowledgement(stop.LeaseToken!, true)));
        clock.Advance(TimeSpan.FromSeconds(28));
        Assert.Empty(registry.LeaseCommands("host"));
        Assert.Contains(registry.GetCommandHistory("host"), command => command.Action == "restart" && command.Status == "Expired");
        var restart = leases.Single(command => command.Action == "restart");
        Assert.False(registry.AcknowledgeCommand("host", restart.Id, new CommandAcknowledgement(restart.LeaseToken!, true)));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionChangeCancelsPendingAndLeasedDestructiveCommandsButNotStart(bool persistent) => Run(persistent, (registry, _, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: SessionA));
        var stop = registry.EnqueueCommand("host", "stop");
        var leased = Assert.Single(registry.LeaseCommands("host", sessionId: SessionA));
        registry.EnqueueCommand("host", "restart");
        registry.EnqueueCommand("host", "start");
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: SessionB));
        Assert.Throws<InvalidOperationException>(() => registry.LeaseCommands("host", sessionId: SessionA));
        Assert.Throws<InvalidOperationException>(() => registry.LeaseCommands("host"));
        Assert.False(registry.AcknowledgeCommand("host", leased.Id, new CommandAcknowledgement(leased.LeaseToken!, true, SessionId: SessionA)));
        Assert.False(registry.AcknowledgeCommand("host", leased.Id, new CommandAcknowledgement(leased.LeaseToken!, true, SessionId: SessionB)));
        Assert.Equal("start", Assert.Single(registry.LeaseCommands("host", sessionId: SessionB)).Action);
        Assert.Equal(2, registry.GetCommandHistory("host").Count(command => command.Status == "Cancelled"));
        Assert.Equal(SessionA, stop.TargetSessionId);
        Assert.Equal(SessionB, registry.EnqueueCommand("host", "stop").TargetSessionId);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameSessionHeartbeatDoesNotCancelAndAckRequiresCurrentSession(bool persistent) => Run(persistent, (registry, _, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: SessionA));
        registry.EnqueueCommand("host", "stop");
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: SessionA.ToUpperInvariant()));
        var leased = Assert.Single(registry.LeaseCommands("host", sessionId: SessionA));
        Assert.False(registry.AcknowledgeCommand("host", leased.Id, new CommandAcknowledgement(leased.LeaseToken!, true)));
        Assert.True(registry.AcknowledgeCommand("host", leased.Id,
            new CommandAcknowledgement(leased.LeaseToken!, true, SessionId: SessionA)));
        Assert.Throws<ArgumentException>(() => registry.RecordHeartbeat("host", new HeartbeatRequest("Host")));
        Assert.Throws<ArgumentException>(() => registry.RecordHeartbeat("bad", new HeartbeatRequest("Bad", SessionId: "invalid")));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradingLegacyHostCancelsUnboundStops(bool persistent) => Run(persistent, (registry, _, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.EnqueueCommand("host", "stop");
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: SessionA));
        Assert.Empty(registry.LeaseCommands("host", sessionId: SessionA));
        Assert.Equal("Cancelled", Assert.Single(registry.GetCommandHistory("host")).Status);
    });

    [Fact]
    public void PanelRestartPreservesSessionAndDeadline() => Run(true, (registry, clock, store) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host", SessionId: SessionA));
        registry.EnqueueCommand("host", "stop");
        using (var reopened = new SqlitePanelStore(store!.DatabasePath, timeProvider: clock))
        {
            var nextPanel = new HostRegistry(reopened, clock);
            Assert.Equal(SessionA, nextPanel.GetHost("host")!.SessionId);
            Assert.Throws<InvalidOperationException>(() => nextPanel.LeaseCommands("host"));
            Assert.Single(nextPanel.LeaseCommands("host", sessionId: SessionA));
        }
        clock.Advance(TimeSpan.FromSeconds(61));
        using var expired = new SqlitePanelStore(store!.DatabasePath, timeProvider: clock);
        Assert.Empty(new HostRegistry(expired, clock).LeaseCommands("host", sessionId: SessionA));
        Assert.Equal("Expired", Assert.Single(expired.GetCommandHistory("host", 10)).Status);
    });

    [Fact]
    public async Task ApiRequiresSessionAndReturnsDeadline()
    {
        var registry = new HostRegistry();
        await using var server = new PanelApiServer(registry, 0);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
        using var heartbeat = await client.PostAsJsonAsync("/api/hosts/host/heartbeat", new HeartbeatRequest("Host", SessionId: SessionA));
        heartbeat.EnsureSuccessStatusCode();
        using var enqueue = await client.PostAsJsonAsync("/api/hosts/host/commands", new CommandRequest("stop"));
        enqueue.EnsureSuccessStatusCode();
        using var missing = await client.GetAsync("/api/hosts/host/commands");
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        var command = Assert.Single((await client.GetFromJsonAsync<HostCommand[]>($"/api/hosts/host/commands?sessionId={SessionA}"))!);
        Assert.Equal(SessionA, command.TargetSessionId);
        Assert.Equal(command.CreatedAtUtc.AddSeconds(60), command.ExpiresAtUtc);
        using var ack = await client.PostAsJsonAsync($"/api/hosts/host/commands/{command.Id}/ack",
            new CommandAcknowledgement(command.LeaseToken!, true, SessionId: SessionA));
        Assert.Equal(HttpStatusCode.NoContent, ack.StatusCode);
    }

    private static void Run(bool persistent, Action<HostRegistry, Clock, SqlitePanelStore?> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var clock = new Clock();
        try
        {
            using var store = persistent ? new SqlitePanelStore(Path.Combine(directory, "panel.db"), timeProvider: clock) : null;
            test(new HostRegistry(store, clock), clock, store);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
