using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.Connection;
using ServerPanel.RemoteControl;
using ServerPanel.Relay;

namespace ServerPanel.Tests;

public sealed class RemoteControlTests
{
    private static readonly Guid Identity = Guid.Parse("d878b5e1-4622-4cff-92a3-3863bb9ed966");
    private const string Reader = "abcdefghijklmnopqrstuvwxyz0123456789_READER_123";
    private const string Operator = "abcdefghijklmnopqrstuvwxyz0123456789_OPERATOR_123";
    private const string Agent = "abcdefghijklmnopqrstuvwxyz0123456789_AGENT_123";
    private static ControlRequest Request(Guid session, string action = "start", string runtime = "stopped") =>
        new(Guid.NewGuid(), Identity, session, "test", action, runtime, DateTimeOffset.UtcNow.AddSeconds(55));

    [Fact]
    public async Task DurableAdmissionDeduplicatesConcurrentRoutesAndSurvivesRestart()
    {
        using var directory = new DirectoryFixture();
        var path = directory.PathFor("control.db");
        var journal = new ControlJournal(path, Identity);
        var other = new ControlJournal(path, Identity);
        var executions = 0;
        ControlRequest request;
        await using (var control = new PanelControlService(journal, _ => Interlocked.Increment(ref executions)))
        {
            request = Request(control.SessionId);
            await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
                (i % 2 == 0 ? journal : other).Accept(request, "test", DateTimeOffset.UtcNow))));
            await WaitFor(() => control.Get(request.RequestId)?.Status == "Succeeded");
            Assert.Equal(1, executions);
            Assert.Throws<ControlConflictException>(() => control.Accept(request with { Action = "restart" }));
        }
        await using var restarted = new PanelControlService(new(path, Identity), _ => Interlocked.Increment(ref executions));
        Assert.Equal("Succeeded", restarted.Accept(request).Status);
        Assert.Equal(1, executions);
    }

    [Fact]
    public async Task InterruptedClaimIsUnknownAndStaleQueuedRequestsNeverExecute()
    {
        using var directory = new DirectoryFixture();
        var journal = new ControlJournal(directory.PathFor("control.db"), Identity);
        var interrupted = Request(Guid.NewGuid());
        journal.Accept(interrupted, "test", DateTimeOffset.UtcNow);
        journal.Transition(interrupted.RequestId, "Queued", "Executing", "claimed", DateTimeOffset.UtcNow);
        var count = 0;
        await using var control = new PanelControlService(journal, _ => Interlocked.Increment(ref count));
        Assert.Equal("Indeterminate", control.Accept(interrupted).Status);
        var stale = Request(Guid.NewGuid());
        var expired = Request(control.SessionId) with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) };
        control.Accept(stale);
        Assert.Equal("Expired", control.Accept(expired).Status);
        await WaitFor(() => control.Get(stale.RequestId)?.Status == "Rejected");
        Assert.Equal(0, count);
        Assert.Throws<ArgumentException>(() => control.Accept(Request(control.SessionId) with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5) }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemoteHostCommandsAreIssuedOnceAndReportAck(bool persistent)
    {
        using var directory = new DirectoryFixture();
        using var store = persistent ? new SqlitePanelStore(directory.PathFor("panel.db")) : null;
        var clock = new Clock();
        var registry = new HostRegistry(store, clock);
        var session = Guid.NewGuid().ToString("N");
        registry.RecordHeartbeat("test", new("Test", SessionId: session));
        var journal = new ControlJournal(directory.PathFor("control.db"), Identity);
        await using var control = new PanelControlService(journal, _ => throw new Exception("Host must not invoke a local process action"), registry);
        var command = Request(control.SessionId, "restart", "session:" + session) with { TargetKind = "host" };
        control.Accept(command);
        await WaitFor(() => control.Get(command.RequestId)?.Status == "HostQueued");
        var issued = Assert.Single(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), session));
        Assert.Equal("remote-" + command.RequestId.ToString("N"), issued.Id);
        Assert.Equal("HostIssued", control.Get(command.RequestId)!.Status);
        Assert.Empty(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), session));
        Assert.True(registry.AcknowledgeCommand("test", issued.Id, new(issued.LeaseToken!, true, SessionId: session)));
        Assert.Equal("Succeeded", control.Get(command.RequestId)!.Status);
        Assert.Equal("Succeeded", control.Accept(command).Status);
        Assert.Single(registry.GetCommandHistory("test"));

        var lost = command with { RequestId = Guid.NewGuid() };
        control.Accept(lost);
        await WaitFor(() => control.Get(lost.RequestId)?.Status == "HostQueued");
        Assert.Single(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), session));
        clock.Advance(6); // Lose the lease response/ACK and reconnect.
        Assert.Empty(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), session));
        Assert.Equal("HostIssued", control.Get(lost.RequestId)!.Status);
        registry.RemoteControlDelivery = null; // Control disabled after a panel restart.
        clock.Advance(6);
        Assert.Empty(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), session));
        var neverIssued = command with { RequestId = Guid.NewGuid() };
        control.Accept(neverIssued);
        await WaitFor(() => control.Get(neverIssued.RequestId)?.Status == "HostQueued");
        Assert.Empty(registry.LeaseCommands("test", TimeSpan.FromSeconds(5), session));
    }

    [Fact]
    public async Task DirectApiSeparatesReadAndControlKeysAndDeduplicatesWrites()
    {
        using var directory = new DirectoryFixture();
        var calls = 0;
        await using var control = new PanelControlService(new(directory.PathFor("control.db"), Identity), _ => Interlocked.Increment(ref calls));
        await using var panel = new PanelApiServer(new HostRegistry(), 0, new PanelRemoteOptions(Identity, Reader, [], Operator), control: control);
        await panel.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(panel.ListeningAddress!) };
        var request = Request(control.SessionId);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Reader);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/v1/panel/commands", request)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Operator);
        var info = await http.GetFromJsonAsync<PanelInfo>("/api/v1/panel/info");
        Assert.Equal(control.SessionId, info!.ControlSessionId);
        using var sdk = new PanelConnectionClient(new(Identity, [new(http.BaseAddress, AllowPrivateHttp: true)]), () => Operator);
        await sdk.SubmitControlAsync(request);
        await sdk.SubmitControlAsync(request);
        await WaitFor(() => control.Get(request.RequestId)?.Status == "Succeeded");
        Assert.Equal("Succeeded", (await sdk.GetControlStatusAsync(request.RequestId))!.Status);
        Assert.Equal(1, calls);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync("/api/v1/panel/commands", request with { Action = "stop" })).StatusCode);
    }

    [Fact]
    public async Task RelayAndDirectShareOneExecutionJournalAcrossLostResponsesAndRelayRestart()
    {
        using var directory = new DirectoryFixture();
        var journal = new ControlJournal(directory.PathFor("panel-control.db"), Identity);
        var calls = 0;
        await using var control = new PanelControlService(journal, _ => Interlocked.Increment(ref calls));
        var options = new RelayOptions(Identity, Agent, Reader, [], Operator, directory.PathFor("relay-control.db"));
        var state = new RelayState(options);
        await using var relay = RelayHost.Build(options, "http://127.0.0.1:0", state);
        await relay.StartAsync();
        var session = Guid.NewGuid();
        var request = Request(control.SessionId);
        var snapshot = new PanelSnapshot(Identity, DateTimeOffset.UtcNow, [], [new("test", "Test", "Other", false, "stopped")], control.SessionId);
        var info = new PanelInfo(1, Identity, "test", ["snapshot", "service-control"], control.SessionId);
        state.Register(new(Identity, session));
        state.Publish(new(Identity, session, 1, info, snapshot));
        using var http = new HttpClient { BaseAddress = new Uri(relay.Urls.Single()) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", Operator);
        (await http.PostAsJsonAsync("/api/v1/panel/commands", request)).EnsureSuccessStatusCode();
        var reply = state.Exchange(new(Identity, session, []));
        Assert.Equal(request, Assert.Single(reply.Requests));
        control.Accept(request, "relay"); // First relay response was lost; direct repeats the same ID.
        control.Accept(request, "direct");
        await WaitFor(() => control.Get(request.RequestId)?.Status == "Succeeded");
        var restartedRelay = new RelayState(options);
        restartedRelay.Register(new(Identity, session));
        Assert.Equal(request, Assert.Single(restartedRelay.Exchange(new(Identity, session, [])).Requests));
        Assert.Equal("Succeeded", control.Accept(request, "relay").Status);
        restartedRelay.Exchange(new(Identity, session, [control.Get(request.RequestId)!]));
        Assert.Equal("Succeeded", restartedRelay.GetControl(request.RequestId)!.Status);
        Assert.Empty(restartedRelay.Exchange(new(Identity, session, [control.Get(request.RequestId)!])).Requests);
        Assert.Equal(1, calls);
        await relay.StopAsync();
    }

    [Fact]
    public async Task RealOutboundConnectorReceivesAndReportsACommand()
    {
        using var directory = new DirectoryFixture();
        var calls = 0;
        await using var control = new PanelControlService(new(directory.PathFor("panel-control.db"), Identity), _ => Interlocked.Increment(ref calls));
        var options = new RelayOptions(Identity, Agent, Reader, [], Operator, directory.PathFor("relay-control.db"));
        await using var relay = RelayHost.Build(options, "http://127.0.0.1:0");
        await relay.StartAsync();
        var origin = new Uri(relay.Urls.Single());
        var sourceInfo = new PanelInfo(1, Identity, "test", ["snapshot", "service-control"], control.SessionId);
        await using var connector = new PanelRelayConnector(new(origin, ConnectionRoute.Relay, true), Identity, Agent,
            _ => Task.FromResult((sourceInfo, new PanelSnapshot(Identity, DateTimeOffset.UtcNow, [],
                [new("test", "Test", "Other", false, "stopped")], control.SessionId))), interval: TimeSpan.FromMilliseconds(50),
            acceptControl: request => control.Accept(request, "relay"), getControl: control.Get);
        connector.Start();
        await WaitFor(() => connector.State == RelayConnectionState.Online);
        using var http = new HttpClient { BaseAddress = origin };
        var request = Request(control.SessionId);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Reader);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/v1/panel/commands", request)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Operator);
        (await http.PostAsJsonAsync("/api/v1/panel/commands", request)).EnsureSuccessStatusCode();
        await WaitFor(async () => (await http.GetFromJsonAsync<ControlResult>($"/api/v1/panel/commands/{request.RequestId}"))!.Status == "Succeeded");
        (await http.PostAsJsonAsync("/api/v1/panel/commands", request)).EnsureSuccessStatusCode();
        Assert.Equal(1, calls);
        await connector.DisposeAsync();
        Assert.Equal("Succeeded", (await http.GetFromJsonAsync<ControlResult>($"/api/v1/panel/commands/{request.RequestId}"))!.Status);
        await relay.StopAsync();
    }

    [Fact]
    public async Task ManagedServiceStartRestartStopAndStaleRuntimeAreCheckedOnRealProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var directory = new DirectoryFixture();
        using var store = new SqlitePanelStore(directory.PathFor("panel.db"));
        using var manager = new ManagedServiceManager(store);
        var profile = manager.AddExecutable(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"));
        manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory.DirectoryPath, "Tests", false, 3, "");
        await using var control = new PanelControlService(new(directory.PathFor("control.db"), Identity), manager.ExecuteRemoteControl);
        try
        {
            var start = Request(control.SessionId) with { ServiceId = profile.Id };
            control.Accept(start);
            await WaitFor(() => control.Get(start.RequestId)?.Status == "Succeeded");
            var before = Assert.Single(manager.GetServices());
            var runtime = ManagedServiceManager.ControlRuntimeId(before);
            var restart = start with { RequestId = Guid.NewGuid(), Action = "restart", ExpectedRuntimeId = runtime };
            control.Accept(restart);
            await WaitFor(() => control.Get(restart.RequestId)?.Status == "Succeeded");
            var after = Assert.Single(manager.GetServices());
            Assert.NotEqual(runtime, ManagedServiceManager.ControlRuntimeId(after));
            control.Accept(restart);
            Assert.Equal(after.ProcessId, Assert.Single(manager.GetServices()).ProcessId);
            var stale = restart with { RequestId = Guid.NewGuid(), Action = "stop" };
            control.Accept(stale);
            await WaitFor(() => control.Get(stale.RequestId)?.Status == "Rejected");
            Assert.True(Assert.Single(manager.GetServices()).IsRunning);
            var stop = stale with { RequestId = Guid.NewGuid(), ExpectedRuntimeId = ManagedServiceManager.ControlRuntimeId(after) };
            control.Accept(stop);
            await WaitFor(() => control.Get(stop.RequestId)?.Status == "Succeeded");
            Assert.False(Assert.Single(manager.GetServices()).IsRunning);
        }
        finally { manager.Stop(profile.Id); }
    }

    [Fact]
    public async Task SdkDoesNotFailOverWritesAfterLostResponseAndFindsTerminalResultOnAnotherRoute()
    {
        var session = Guid.NewGuid();
        var command = Request(session);
        var posts = new List<string>();
        using var client = new PanelConnectionClient(new(Identity,
            [new(new Uri("https://first.example.com")), new(new Uri("https://backup.example.com"))]), () => Operator,
            new Handler(async (request, ct) =>
            {
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal(command, await request.Content!.ReadFromJsonAsync<ControlRequest>(ct));
                    posts.Add(request.RequestUri!.Host);
                    throw new HttpRequestException("Reply lost after accepting the command");
                }
                if (request.RequestUri!.AbsolutePath.EndsWith("info"))
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PanelInfo(1, Identity, "test", ["snapshot", "service-control"], session)) };
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ControlResult(command,
                    request.RequestUri.Host == "first.example.com" ? "Dispatched" : "Succeeded", "test", DateTimeOffset.UtcNow))
                };
            }));
        var uncertain = await Assert.ThrowsAsync<ControlDeliveryUncertainException>(() => client.SubmitControlAsync(command));
        Assert.Equal(command.RequestId, uncertain.RequestId);
        Assert.Equal(new[] { "first.example.com" }, posts);
        Assert.Equal("Succeeded", (await client.GetControlStatusAsync(command.RequestId))!.Status);
    }

    [Theory]
    [InlineData(12)]
    [InlineData(13)]
    public void PreviousRemoteSchemasUpgradeWithBackupAndSignedControlCompatibility(int oldVersion)
    {
        using var directory = new DirectoryFixture();
        var path = directory.PathFor("panel.db");
        using (var initial = new SqlitePanelStore(path)) { }
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = oldVersion == 12 ? "DROP TABLE remote_control_compatibility; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=12" : "UPDATE remote_control_compatibility SET protocol=1; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=13";
            command.ExecuteNonQuery();
        }
        using var upgraded = new SqlitePanelStore(path);
        Assert.Single(Directory.GetFiles(Path.Combine(directory.DirectoryPath, "backups"), $"before-v{oldVersion}-to-v15-*.db"));
        using var check = new SqliteConnection($"Data Source={path};Pooling=False");
        check.Open();
        using var version = check.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        Assert.Equal(15L, version.ExecuteScalar());
        version.CommandText = "SELECT protocol FROM remote_control_compatibility WHERE id=1";
        Assert.Equal(2L, version.ExecuteScalar());
    }

    private static Task WaitFor(Func<bool> condition) => WaitFor(() => Task.FromResult(condition()));
    private static async Task WaitFor(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition()) await Task.Delay(20, deadline.Token);
    }
    private sealed class DirectoryFixture : IDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        public DirectoryFixture() => Directory.CreateDirectory(DirectoryPath);
        public string PathFor(string file) => Path.Combine(DirectoryPath, file);
        public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(DirectoryPath, true); }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
