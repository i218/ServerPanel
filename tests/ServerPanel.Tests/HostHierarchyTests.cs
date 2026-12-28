using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;
using ServerPanel.Connection;
using ServerPanel.Relay;

namespace ServerPanel.Tests;

public sealed class HostHierarchyTests
{
    [Theory]
    [InlineData(780)]
    [InlineData(650)]
    public async Task BranchControlsLeaveMetricsAndActivityVisible(double height)
    {
        await using var ui = UiTestSession.Start();
        await ui.Dispatch(() =>
        {
            var registry = new HostRegistry();
            registry.RecordHeartbeat("root", new("Controller", SessionId: Session(), SupportsBranchControl: true));
            registry.RecordHeartbeat("child", new("Child", ParentId: "root"));
            using var manager = new ManagedServiceManager(null);
            using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
            var window = new ServerPanel.App.Views.MainWindow { Height = height, DataContext = model };
            window.Show();
            try
            {
                for (var i = 0; i < 5; i++) { window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
                var metrics = window.FindControl<ScrollViewer>("HostMetrics")!;
                Assert.True(metrics.Viewport.Height >= 100, $"Metrics viewport: {metrics.Viewport.Height}");
                var activity = window.FindControl<TabControl>("HostActivityTabs")!;
                Assert.True(activity.Bounds.Height >= 60, $"Activity height: {activity.Bounds.Height}");
                var button = window.GetVisualDescendants().OfType<Button>().Single(item => item.Content as string == "Stop branch");
                var point = button.TranslatePoint(default(Point), window)!.Value;
                Assert.InRange(point.Y, 0, window.Height - button.Bounds.Height);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }
    private static string Session() => Guid.NewGuid().ToString("N");
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RelationshipsSurviveRestartAndCyclesAreRejected(bool persistent)
    {
        using var files = new Files(); using var store = persistent ? new SqlitePanelStore(files.Path("panel.db")) : null;
        var registry = new HostRegistry(store);
        registry.RecordHeartbeat("child", new("Child", ParentId: "root"));
        Assert.Equal("No link via root", Assert.Single(HostHierarchy.Build(registry.GetHosts(), DateTimeOffset.UtcNow)).Summary);
        registry.RecordHeartbeat("root", new("Root", SessionId: Session(), SupportsBranchControl: true));
        registry.RecordHeartbeat("leaf", new("Leaf", ParentId: "child"));
        Assert.Throws<ArgumentException>(() => registry.RecordHeartbeat("ROOT", new("Root", ParentId: "leaf")));
        Assert.Throws<ArgumentException>(() => registry.RecordHeartbeat("child", new("Child", ParentId: "CHILD")));
        Assert.Throws<ArgumentException>(() => registry.RecordHeartbeat("bad", new("Bad", SupportsBranchControl: true)));
        Assert.Equal("root", registry.GetHost("child")!.ParentId);
        if (store is not null)
        {
            using var reopened = new SqlitePanelStore(store.DatabasePath);
            var loaded = new HostRegistry(reopened);
            Assert.Equal("child", loaded.GetHost("leaf")!.ParentId);
            Assert.True(loaded.GetHost("root")!.SupportsBranchControl);
        }
        registry.RecordHeartbeat("child", new("Child"));
        Assert.Null(registry.GetHost("child")!.ParentId);
    }
    [Fact]
    public void AggregateStatusKeepsParentHealthSeparateAndGroupsLostChildren()
    {
        var clock = new Clock(); var registry = new HostRegistry(timeProvider: clock);
        registry.RecordHeartbeat("root", new("MIE", Health: "Stopped", Category: "MIE"));
        void Children()
        {
            registry.RecordHeartbeat("proxy", new("Proxy", Health: "Stopped", ParentId: "root"));
            registry.RecordHeartbeat("lobby", new("Lobby", ParentId: "root"));
            registry.RecordHeartbeat("game", new("Game", ParentId: "root"));
        }
        Children();
        var root = HostHierarchy.Build(registry.GetHosts(), clock.GetUtcNow()).Single(node => node.Host.Id == "root");
        Assert.Equal("Stopped", root.Host.Health); Assert.Equal(3, root.Descendants); Assert.Equal(2, root.ReadyDescendants);
        clock.Advance(60); Children();
        var lost = HostHierarchy.Build(registry.GetHosts(), clock.GetUtcNow());
        Assert.Equal(0, registry.GetSummary().OnlineHosts);
        Assert.All(lost.Where(node => node.Host.Id != "root"), node => { Assert.Equal("MIE", node.UnavailableAncestor); Assert.False(node.Ready); });
        registry.RecordHeartbeat("root", new("MIE", Category: "MIE"));
        Assert.All(HostHierarchy.Build(registry.GetHosts(), clock.GetUtcNow()), node => Assert.Null(node.UnavailableAncestor));
    }
    [Fact]
    public void DeepTreesUseIterativeTraversal()
    {
        var now = DateTimeOffset.UtcNow;
        var hosts = Enumerable.Range(0, 4000).Select(i => new HostSnapshot(i.ToString(), "Host " + i, "Test", "", 0, 0, 0, 0, 0, "1", "Healthy", now,
            i == 0 ? "Root category" : "Child category", ParentId: i == 0 ? null : (i - 1).ToString())).ToArray();
        Assert.True(HostRelationships.IsAcyclic(hosts.Select(host => new HostReference(host.Id, host.ParentId))));
        var tree = HostHierarchy.Build(hosts, now);
        Assert.Equal(3999, tree[0].Descendants); Assert.Equal(3999, tree[^1].Depth);
        Assert.All(tree, node => Assert.Equal("Root category", node.RootCategory));
    }
    [Fact]
    public void SearchKeepsAncestorsAndCollapseSelectsTheVisibleParent()
    {
        var registry = new HostRegistry(); registry.RecordHeartbeat("mie", new("MIE", Category: "MIE"));
        registry.RecordHeartbeat("proxy", new("Proxy", Category: "Other", ParentId: "mie"));
        registry.RecordHeartbeat("game", new("Game", Category: "Other", ParentId: "mie"));
        using var manager = new ManagedServiceManager(null);
        using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
        model.SelectedCategory = "MIE"; Assert.Equal(3, model.Hosts.Count);
        model.SelectedHost = model.Hosts.Single(host => host.Id == "proxy");
        model.Hosts.Single(host => host.Id == "mie").ToggleBranchCommand.Execute(null);
        Assert.Single(model.Hosts); Assert.Equal("mie", model.SelectedHost!.Id);
        model.ApplicationSearch = "Proxy";
        Assert.Equal(new[] { "mie", "proxy" }, model.Hosts.Select(host => host.Id));
        Assert.Equal(16, model.Hosts[1].Indent.Left);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BranchCommandsRequireCapabilityAndStayOnParentSession(bool persistent)
    {
        using var files = new Files(); using var store = persistent ? new SqlitePanelStore(files.Path("panel.db")) : null;
        var registry = new HostRegistry(store); var session = Session();
        registry.RecordHeartbeat("root", new("Root", SessionId: session));
        registry.RecordHeartbeat("child", new("Child", SessionId: Session(), ParentId: "root"));
        Assert.Throws<InvalidOperationException>(() => registry.EnqueueCommand("root", "start-tree"));
        registry.RecordHeartbeat("root", new("Root", SessionId: session, SupportsBranchControl: true));
        var command = registry.EnqueueCommand("root", "start-tree"); Assert.Equal(session, command.TargetSessionId);
        var lease = Assert.Single(registry.LeaseCommands("root", sessionId: session)); Assert.Equal(command.Id, lease.Id);
        Assert.Empty(registry.GetCommandHistory("child"));
        Assert.True(registry.AcknowledgeCommand("root", lease.Id, new(lease.LeaseToken!, true, "Branch ready", session)));
        var old = registry.EnqueueCommand("root", "stop-tree");
        registry.RecordHeartbeat("root", new("Root", SessionId: Session(), SupportsBranchControl: true));
        Assert.Equal("Cancelled", registry.GetCommandHistory("root").Single(row => row.Id == old.Id).Status);
        Assert.Empty(registry.GetCommandHistory("child"));
    }
    [Fact]
    public async Task RemoteBranchAttemptIsDeduplicatedAndOnlyParentAcknowledgesIt()
    {
        using var files = new Files(); var registry = new HostRegistry(); var session = Session(); var instance = Guid.NewGuid();
        registry.RecordHeartbeat("root", new("Root", SessionId: session, SupportsBranchControl: true));
        registry.RecordHeartbeat("child", new("Child", ParentId: "root"));
        await using var control = new PanelControlService(new(files.Path("control.db"), instance), _ => throw new Exception("Must not execute a local process action"), registry);
        var command = new ControlRequest(Guid.NewGuid(), instance, control.SessionId, "root", "restart-tree", "session:" + session, DateTimeOffset.UtcNow.AddSeconds(55), "host");
        Assert.False(ControlProtocol.Valid(command with { TargetKind = "service" }));
        control.Accept(command); control.Accept(command, "relay");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (control.Get(command.RequestId)?.Status != "HostQueued") await Task.Delay(20, timeout.Token);
        var issued = Assert.Single(registry.LeaseCommands("root", sessionId: session));
        Assert.Empty(registry.LeaseCommands("root", sessionId: session)); Assert.Empty(registry.GetCommandHistory("child"));
        Assert.True(registry.AcknowledgeCommand("root", issued.Id, new(issued.LeaseToken!, true, "Done", session)));
        Assert.Equal("Succeeded", control.Get(command.RequestId)!.Status);
    }
    [Fact]
    public async Task HttpAcceptsOptionalParentAndKeepsRawOutputIntact()
    {
        var registry = new HostRegistry(); await using var api = new PanelApiServer(registry, 0); await api.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(api.ListeningAddress!) }; var session = Session();
        (await http.PostAsJsonAsync("api/hosts/child/heartbeat", new HeartbeatRequest("Child", SessionId: session, ParentId: "root"))).EnsureSuccessStatusCode();
        Assert.Equal("root", registry.GetHost("child")!.ParentId);
        var raw = "\u001b[33m[12:00:00 WARN]: [Plugin]: warning\u001b[0m";
        (await http.PostAsJsonAsync("api/hosts/child/output", new OutputBatchRequest([new(raw)], session))).EnsureSuccessStatusCode();
        Assert.Equal(raw, Assert.Single(registry.GetOutput("child")).Text);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("api/hosts/root/heartbeat", new HeartbeatRequest("Root", ParentId: "child"))).StatusCode);
    }
    [Fact]
    public void SignedHierarchyCannotBeStrippedOrReparentedAndRelayRejectsCycles()
    {
        using var issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256); var instance = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var root = new PanelHost("root", "Root", "MIE", "Healthy", now, 0, 0, 0, 0, 0, SupportsBranchControl: true);
        var child = root with { Id = "child", ParentId = "root", SupportsBranchControl = false };
        var signed = AccountCrypto.SignSnapshot(new(instance, now, [root, child], []), issuer); var pin = AccountCrypto.PublicKey(issuer);
        Assert.True(AccountCrypto.VerifySnapshot(JsonSerializer.Deserialize<PanelSnapshot>(JsonSerializer.Serialize(signed))!, pin));
        Assert.False(AccountCrypto.VerifySnapshot(signed with { Hosts = [root, child with { ParentId = null }] }, pin));
        Assert.False(AccountCrypto.VerifySnapshot(signed with { Hosts = [root with { SupportsBranchControl = false }, child with { ParentId = null }] }, pin));
        var state = new RelayState(new(instance, AccountCrypto.Secret(), AccountCrypto.Secret())); var publisher = Guid.NewGuid(); state.Register(new(instance, publisher));
        var info = new PanelInfo(1, instance, "test", ["snapshot"]);
        Assert.Equal(RelayAcceptance.Invalid, state.Publish(new(instance, publisher, 1, info, new(instance, now, [root with { ParentId = "child" }, child], []))));
        Assert.Equal(RelayAcceptance.Accepted, state.Publish(new(instance, publisher, 1, info, new(instance, now, [root, child], []))));
    }
    [Fact]
    public void RelayRequiresExplicitBranchCapabilityEvenWithOperatorCredentials()
    {
        using var files = new Files(); var instance = Guid.NewGuid(); var publisher = Guid.NewGuid(); var control = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var state = new RelayState(new(instance, AccountCrypto.Secret(), AccountCrypto.Secret(), [], AccountCrypto.Secret(), files.Path("relay.db")));
        state.Register(new(instance, publisher));
        var root = new PanelHost("root", "Root", "MIE", "Healthy", now, 0, 0, 0, 0, 0, "session:test");
        var info = new PanelInfo(1, instance, "test", ["snapshot", "service-control"], control);
        state.Publish(new(instance, publisher, 1, info, new(instance, now, [root], [], control)));
        var request = new ControlRequest(Guid.NewGuid(), instance, control, "root", "start-tree", root.RuntimeId!, now.AddSeconds(55), "host");
        Assert.Throws<ServerPanel.RemoteControl.ControlConflictException>(() => state.QueueControl(request));
        state.Publish(new(instance, publisher, 2, info, new(instance, now, [root with { SupportsBranchControl = true }], [], control)));
        Assert.Equal("Queued", state.QueueControl(request).Status);
    }
    [Fact]
    public void Schema14UpgradeBacksUpBeforeAddingHierarchy()
    {
        using var files = new Files(); var path = files.Path("panel.db");
        using (var store = new SqlitePanelStore(path)) new HostRegistry(store).RecordHeartbeat("old", new("Old host"));
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        { db.Open(); using var command = db.CreateCommand(); command.CommandText = "ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=14"; command.ExecuteNonQuery(); }
        using var upgraded = new SqlitePanelStore(path); var host = Assert.Single(upgraded.LoadHosts()); Assert.Null(host.ParentId); Assert.False(host.SupportsBranchControl);
        var backup = Assert.Single(Directory.GetFiles(files.Path("backups"), "before-v14-to-v15-*.db"));
        using var original = new SqliteConnection($"Data Source={backup};Pooling=False"); original.Open(); using var version = original.CreateCommand(); version.CommandText = "PRAGMA user_version";
        Assert.Equal(14L, version.ExecuteScalar());
    }
    private sealed class Clock : TimeProvider
    { private DateTimeOffset _now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => _now; public void Advance(int seconds) => _now = _now.AddSeconds(seconds); }
    private sealed class Files : IDisposable
    {
        private readonly string _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ServerPanel.Hierarchy.Tests", Guid.NewGuid().ToString("N"));
        public string Path(string relative) => System.IO.Path.Combine(_root, relative);
        public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    }
}
