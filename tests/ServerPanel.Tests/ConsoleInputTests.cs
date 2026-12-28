using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.Tests;

public sealed class ConsoleInputTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
    private static readonly string Session = Guid.NewGuid().ToString("N");
    public ConsoleInputTests() => Directory.CreateDirectory(_directory);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("one\ntwo")]
    [InlineData("one\rtwo")]
    [InlineData("one\0two")]
    [InlineData("\u001b[31m")]
    [InlineData("one\u2028two")]
    [InlineData("one\u2029two")]
    public void RejectsEmptyMultilineAndControlInput(string text) => Assert.Throws<ArgumentException>(() => ConsoleInput.Validate(text));

    [Fact]
    public void PreservesLiteralInputAndBoundsLength()
    {
        Assert.Equal("  say 'hello'; & rm --literal  ", ConsoleInput.Validate("  say 'hello'; & rm --literal  "));
        Assert.Equal(2000, ConsoleInput.Validate(new string('x', 2000)).Length);
        Assert.Throws<ArgumentException>(() => ConsoleInput.Validate(new string('x', 2001)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueueRequiresCapabilityAndExactSessionAndPersistsPayload(bool persistent)
    {
        using var store = persistent ? new SqlitePanelStore(Path.Combine(_directory, "panel.db")) : null;
        var registry = new HostRegistry(store);
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: Session));
        Assert.Throws<InvalidOperationException>(() => registry.EnqueueCommand("test", "console", "help", Session));
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: Session, SupportsConsoleInput: true));
        Assert.Throws<InvalidOperationException>(() => registry.EnqueueCommand("test", "console", "help"));
        Assert.Throws<InvalidOperationException>(() => registry.EnqueueCommand("test", "console", "help", Guid.NewGuid().ToString("N")));
        Assert.Throws<ArgumentException>(() => registry.EnqueueCommand("test", "stop", "help"));
        var queued = registry.EnqueueCommand("test", "console", "say literal '; --", Session);
        Assert.Equal(Session, queued.TargetSessionId);
        Assert.Equal(queued.CreatedAtUtc.AddSeconds(60), queued.ExpiresAtUtc);
        var leased = Assert.Single(registry.LeaseCommands("test", sessionId: Session));
        Assert.Equal("say literal '; --", leased.Input);
        Assert.True(registry.AcknowledgeCommand("test", leased.Id, new CommandAcknowledgement(leased.LeaseToken!, true, "received", Session)));
        Assert.Equal("received", Assert.Single(registry.GetCommandHistory("test")).Result);
        if (store is not null)
        {
            using var reopened = new SqlitePanelStore(store.DatabasePath);
            Assert.Equal(leased.Input, Assert.Single(reopened.GetCommandHistory("test", 20)).Input);
            // Capability is deliberately not restored: a fresh heartbeat must opt in again.
            Assert.False(new HostRegistry(reopened).GetHost("test")!.SupportsConsoleInput);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SessionChangeCancelsConsoleCommands(bool persistent)
    {
        using var store = persistent ? new SqlitePanelStore(Path.Combine(_directory, "panel.db")) : null;
        var registry = new HostRegistry(store);
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: Session, SupportsConsoleInput: true));
        registry.EnqueueCommand("test", "console", "quit", Session);
        var lease = Assert.Single(registry.LeaseCommands("test", sessionId: Session));
        var next = Guid.NewGuid().ToString("N");
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: next, SupportsConsoleInput: true));
        Assert.Empty(registry.LeaseCommands("test", sessionId: next));
        Assert.Equal("Cancelled", Assert.Single(registry.GetCommandHistory("test")).Status);
        Assert.False(registry.AcknowledgeCommand("test", lease.Id, new CommandAcknowledgement(lease.LeaseToken!, true, SessionId: next)));
    }

    [Fact]
    public async Task ApiLeasesLiteralInputAndRejectsUnsupportedClients()
    {
        var registry = new HostRegistry();
        await using var server = new PanelApiServer(registry, 0);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: Session));
        using var unsupported = await client.PostAsJsonAsync("/api/hosts/test/commands", new CommandRequest("console", "help", Session));
        Assert.Equal(HttpStatusCode.Conflict, unsupported.StatusCode);
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: Session, SupportsConsoleInput: true));
        using var invalid = await client.PostAsJsonAsync("/api/hosts/test/commands", new CommandRequest("console", "x\ny", Session));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var accepted = await client.PostAsJsonAsync("/api/hosts/test/commands", new CommandRequest("console", "say hello", Session));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var commands = await client.GetFromJsonAsync<HostCommand[]>("/api/hosts/test/commands?sessionId=" + Session);
        Assert.Equal("say hello", Assert.Single(commands!).Input);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaleCapabilityCannotQueueAndPendingInputExpiresAtSixtySeconds(bool persistent)
    {
        var clock = new Clock();
        using var store = persistent ? new SqlitePanelStore(Path.Combine(_directory, "panel.db"), timeProvider: clock) : null;
        var registry = new HostRegistry(store, clock);
        registry.RecordHeartbeat("test", new HeartbeatRequest("Test", SessionId: Session, SupportsConsoleInput: true));
        registry.EnqueueCommand("test", "console", "help", Session);
        clock.Now = clock.Now.AddSeconds(31);
        Assert.Throws<InvalidOperationException>(() => registry.EnqueueCommand("test", "console", "too late", Session));
        clock.Now = clock.Now.AddSeconds(29);
        Assert.Empty(registry.LeaseCommands("test", sessionId: Session));
        Assert.Equal("Expired", Assert.Single(registry.GetCommandHistory("test")).Status);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task LocalInputReachesOnlySelectedProcessAndStalePidDoesNotPoisonThePipe()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var store = new SqlitePanelStore(Path.Combine(_directory, "panel.db"));
        using var manager = new ManagedServiceManager(store);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var profile = manager.AddExecutable(executable);
        manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"while ($null -ne ($line = [Console]::ReadLine())) { [Console]::WriteLine('echo:' + $line) }\"", _directory, "Tests", false, 3, "", true, 3, consoleInputEnabled: true);
        manager.Start(profile.Id);
        try
        {
            var running = Assert.Single(manager.GetServices());
            Assert.True(running.CanWriteInput);
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SendInputAsync(profile.Id, -1, running.Profile.ProcessStartedUtc!.Value, "wrong"));
            await manager.SendInputAsync(profile.Id, running.ProcessId!.Value, running.Profile.ProcessStartedUtc!.Value, "hello; literal");
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!manager.GetOutput(profile.Id).Any(line => line.Text == "echo:hello; literal") && DateTime.UtcNow < deadline) await Task.Delay(100);
            Assert.Contains(manager.GetOutput(profile.Id), line => line.Text == "echo:hello; literal");
            Assert.DoesNotContain(manager.GetOutput(profile.Id), line => line.Text.Contains("wrong"));
            using var reattached = new ManagedServiceManager(store);
            var attached = Assert.Single(reattached.GetServices());
            Assert.True(attached.IsRunning);
            Assert.Equal(running.ProcessId, attached.ProcessId);
            Assert.False(attached.CanWriteInput);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reattached.SendInputAsync(profile.Id, running.ProcessId.Value, running.Profile.ProcessStartedUtc.Value, "not attached"));
        }
        finally { manager.Stop(profile.Id); }
    }

    [Fact]
    public async Task ViewModelSendsOnceAndClearsDraftOnTargetChange()
    {
        var registry = new HostRegistry();
        registry.RecordHeartbeat("one", new HeartbeatRequest("One", SessionId: Session, SupportsConsoleInput: true));
        registry.RecordHeartbeat("two", new HeartbeatRequest("Two"));
        using var manager = new ManagedServiceManager(null);
        using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false);
        model.SelectedHost = new HostItemViewModel(registry.GetHost("one")!);
        Assert.True(model.CanSendConsoleInput);
        model.ConsoleInputText = "help";
        await model.SendConsoleInputCommand.ExecuteAsync(null);
        Assert.Equal("help", Assert.Single(registry.GetCommandHistory("one")).Input);
        Assert.Empty(model.ConsoleInputText);
        model.ConsoleInputText = "do not send to two";
        model.SelectedHost = new HostItemViewModel(registry.GetHost("two")!);
        Assert.Empty(model.ConsoleInputText);
        Assert.False(model.CanSendConsoleInput);
        Assert.Empty(registry.GetCommandHistory("two"));
    }

    [Fact]
    public async Task AProcessThatDoesNotReadInputCannotBlockConsoleIndefinitely()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var store = new SqlitePanelStore(Path.Combine(_directory, "panel.db"));
        using var manager = new ManagedServiceManager(store);
        var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var profile = manager.AddExecutable(executable);
        manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"[Console]::WriteLine('ready'); Start-Sleep -Seconds 60\"", _directory, "Tests", false, 3, "", true, 3, consoleInputEnabled: true);
        manager.Start(profile.Id);
        try
        {
            var readyDeadline = DateTime.UtcNow.AddSeconds(10);
            while (!manager.GetOutput(profile.Id).Any(line => line.Text == "ready") && DateTime.UtcNow < readyDeadline) await Task.Delay(50);
            Assert.Contains(manager.GetOutput(profile.Id), line => line.Text == "ready");
            var running = Assert.Single(manager.GetServices());
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var timedOut = false;
            for (var attempt = 0; attempt < 64 && !timedOut; attempt++)
            {
                try { await manager.SendInputAsync(profile.Id, running.ProcessId!.Value, running.Profile.ProcessStartedUtc!.Value, new string('x', 2000)); }
                catch (OperationCanceledException) { timedOut = true; }
            }
            Assert.True(timedOut, "Expected the unread pipe to fill and time out.");
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(12));
            Assert.False(Assert.Single(manager.GetServices()).CanWriteInput);
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.SendInputAsync(profile.Id, running.ProcessId!.Value, running.Profile.ProcessStartedUtc!.Value, "do not retry"));
        }
        finally { manager.Stop(profile.Id); }
    }

    [Fact]
    public void Schema11MigrationPreservesRawOutputAndOldCommands()
    {
        var path = Path.Combine(_directory, "panel.db");
        using (var store = new SqlitePanelStore(path))
        {
            var registry = new HostRegistry(store);
            registry.RecordHeartbeat("test", new HeartbeatRequest("Test"));
            registry.EnqueueCommand("test", "start");
            registry.RecordOutput("test", new OutputBatchRequest([new("INFO: preserved")]));
        }
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE host_commands DROP COLUMN input; ALTER TABLE managed_services DROP COLUMN console_input_enabled; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=11;";
            command.ExecuteNonQuery();
        }
        using var migrated = new SqlitePanelStore(path);
        Assert.Null(Assert.Single(migrated.GetCommandHistory("test", 20)).Input);
        Assert.Equal("INFO: preserved", Assert.Single(migrated.GetOutput("host", "test")).Text);
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "backups"), "before-v11-to-v15-*.db"));
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_directory, recursive: true); }
}
