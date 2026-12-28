using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.Tests;

public sealed class HostMessageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessagesAreInformationalIdempotentAndHostScoped(bool persistent) => WithRegistry(persistent, (registry, clock, _) =>
    {
        registry.RecordHeartbeat("game", new HeartbeatRequest("Game"));
        registry.RecordHeartbeat("bot", new HeartbeatRequest("Bot"));
        var id = Guid.NewGuid().ToString("N");
        var notices = 0;
        registry.MessagesChanged += (_, _) => { notices++; Assert.NotEmpty(registry.GetMessages()); };
        var message = registry.RecordMessage("GAME", new HostMessageRequest("На сервере игроки. Отправьте Stop ещё раз, если да.", id));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(message, registry.RecordMessage("game", new HostMessageRequest(message.Message, id)));
        Assert.Single(registry.GetMessages("game"));
        Assert.Equal(2, notices);
        Assert.Throws<InvalidOperationException>(() => registry.RecordMessage("game", new HostMessageRequest("Different", id)));
        registry.RecordMessage("bot", new HostMessageRequest("Different host", id));
        Assert.Equal(2, registry.GetMessages().Count);
        Assert.Empty(registry.GetCommandHistory("game"));
        Assert.Empty(registry.LeaseCommands("game"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessagesValidateBeforeStorage(bool persistent) => WithRegistry(persistent, (registry, _, _) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        Assert.Throws<KeyNotFoundException>(() => registry.RecordMessage("unknown", new HostMessageRequest("Hello")));
        foreach (var text in new[] { "", "  ", "bad\0text", new string('a', 2001), null! })
            Assert.Throws<ArgumentException>(() => registry.RecordMessage("host", new HostMessageRequest(text)));
        Assert.Throws<ArgumentException>(() => registry.RecordMessage("host", new HostMessageRequest("Hello", "../bad")));
        Assert.Empty(registry.GetMessages());
        registry.RecordMessage("host", new HostMessageRequest(new string('a', 2000)));
        Assert.Equal(2000, Assert.Single(registry.GetMessages()).Message.Length);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAnAcceptedAckCreatesAReplyAndNeverRequeuesCommand(bool persistent) => WithRegistry(persistent, (registry, clock, _) =>
    {
        registry.RecordHeartbeat("game", new HeartbeatRequest("Game"));
        registry.RecordHeartbeat("other", new HeartbeatRequest("Other"));
        registry.EnqueueCommand("game", "stop");
        var command = Assert.Single(registry.LeaseCommands("game"));
        var ack = new CommandAcknowledgement(command.LeaseToken!, false, "Players online. Send Stop again if yes.");
        Assert.False(registry.AcknowledgeCommand("other", command.Id, ack));
        Assert.False(registry.AcknowledgeCommand("game", command.Id, ack with { LeaseToken = "wrong" }));
        Assert.Empty(registry.GetMessages());
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(registry.AcknowledgeCommand("game", command.Id, ack));
        var renewed = Assert.Single(registry.LeaseCommands("game"));
        Assert.True(registry.AcknowledgeCommand("game", renewed.Id, ack with { LeaseToken = renewed.LeaseToken! }));
        var message = Assert.Single(registry.GetMessages("game"));
        Assert.Equal(command.Id, message.CommandId);
        Assert.Equal(ack.Result, message.Message);
        Assert.Equal("Failed", Assert.Single(registry.GetCommandHistory("game")).Status);
        Assert.Empty(registry.LeaseCommands("game"));
        Assert.False(registry.AcknowledgeCommand("game", renewed.Id, ack with { LeaseToken = renewed.LeaseToken! }));
        Assert.Single(registry.GetMessages());
        registry.EnqueueCommand("game", "stop");
        Assert.NotEqual(command.Id, Assert.Single(registry.LeaseCommands("game")).Id);
    });

    [Fact]
    public void MessagesSurviveRestartAndBackupThenExpireWithRetention() => WithRegistry(true, (registry, clock, store) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.RecordMessage("host", new HostMessageRequest("Persistent message"));
        var directory = Path.GetDirectoryName(store!.DatabasePath)!;
        var backup = Path.Combine(directory, "backup.db");
        store.CreateBackup(backup);
        var restoredPath = Path.Combine(directory, "restored.db");
        SqlitePanelStore.RestoreToNewDatabase(backup, restoredPath);
        using (var restored = new SqlitePanelStore(restoredPath, timeProvider: clock))
            Assert.Equal("Persistent message", Assert.Single(restored.GetHostMessages(null, 10)).Message);
        using (var reopened = new SqlitePanelStore(store.DatabasePath, timeProvider: clock))
            Assert.Single(reopened.GetHostMessages("host", 10));
        clock.Advance(TimeSpan.FromDays(31));
        using var pruned = new SqlitePanelStore(store.DatabasePath, timeProvider: clock);
        Assert.Empty(pruned.GetHostMessages(null, 10));
    });

    [Fact]
    public void V8MigrationBackfillsExistingCommandResults() => WithRegistry(true, (registry, clock, store) =>
    {
        registry.RecordHeartbeat("host", new HeartbeatRequest("Host"));
        registry.EnqueueCommand("host", "stop");
        var leased = Assert.Single(registry.LeaseCommands("host"));
        registry.AcknowledgeCommand("host", leased.Id, new CommandAcknowledgement(leased.LeaseToken!, false, "Existing reply"));
        using (var connection = new SqliteConnection($"Data Source={store!.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE managed_services DROP COLUMN console_input_enabled; ALTER TABLE host_commands DROP COLUMN input; DROP TABLE latest_output; ALTER TABLE hosts DROP COLUMN session_id; ALTER TABLE host_commands DROP COLUMN expires_at_utc; ALTER TABLE host_commands DROP COLUMN target_session_id; DROP TABLE host_messages; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=8;";
            command.ExecuteNonQuery();
        }
        using var migrated = new SqlitePanelStore(store!.DatabasePath, timeProvider: clock);
        var reply = Assert.Single(migrated.GetHostMessages("host", 10));
        Assert.Equal("Existing reply", reply.Message);
        Assert.Equal(leased.Id, reply.CommandId);
        Assert.Single(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "backups"), "*.db"));
    });

    [Fact]
    public Task ApiAcceptsMessagesAndExistingAckResults() => WithRegistryAsync();

    private static async Task WithRegistryAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            var registry = new HostRegistry(store);
            await using var server = new PanelApiServer(registry, 0);
            await server.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
            using var heartbeat = await client.PostAsJsonAsync("/api/hosts/game/heartbeat", new HeartbeatRequest("Game"));
            heartbeat.EnsureSuccessStatusCode();
            var request = new HostMessageRequest("Players online; send Stop again if yes.", Guid.NewGuid().ToString("N"));
            using var response = await client.PostAsJsonAsync("/api/hosts/game/messages", request);
            response.EnsureSuccessStatusCode();
            using var repeat = await client.PostAsJsonAsync("/api/hosts/game/messages", request);
            repeat.EnsureSuccessStatusCode();
            using var conflict = await client.PostAsJsonAsync("/api/hosts/game/messages", request with { Message = "Different" });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            using var invalid = await client.PostAsJsonAsync("/api/hosts/game/messages", new HostMessageRequest(""));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var unknown = await client.PostAsJsonAsync("/api/hosts/missing/messages", request);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            using var queue = await client.PostAsJsonAsync("/api/hosts/game/commands", new CommandRequest("stop"));
            queue.EnsureSuccessStatusCode();
            var command = Assert.Single((await client.GetFromJsonAsync<HostCommand[]>("/api/hosts/game/commands"))!);
            using var ack = await client.PostAsJsonAsync($"/api/hosts/game/commands/{command.Id}/ack",
                new CommandAcknowledgement(command.LeaseToken!, false, "Stop declined: players online."));
            Assert.Equal(HttpStatusCode.NoContent, ack.StatusCode);
            var messages = (await client.GetFromJsonAsync<HostMessage[]>("/api/hosts/game/messages"))!;
            Assert.Equal(2, messages.Length);
            Assert.Contains(messages, message => message.CommandId == command.Id);
            Assert.Equal(2, (await client.GetFromJsonAsync<HostMessage[]>("/api/messages?limit=500"))!.Length);
            Assert.Empty((await client.GetFromJsonAsync<HostCommand[]>("/api/hosts/game/commands"))!);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public void ViewModelDisplaysMessagesFiltersThemAndDoesNotIssueCommands() => WithRegistry(false, (registry, clock, _) =>
    {
        registry.RecordHeartbeat("game", new HeartbeatRequest("Game", Category: "Games"));
        registry.RecordMessage("game", new HostMessageRequest("Players online"));
        clock.Advance(TimeSpan.FromHours(2));
        registry.RecordHeartbeat("bot", new HeartbeatRequest("Bot", Category: "Bots"));
        registry.RecordMessage("bot", new HostMessageRequest("Bot started"));
        using var manager = new ManagedServiceManager(null);
        using var model = new MainWindowViewModel(registry, manager, startStatusTimer: false, timeProvider: clock);
        Assert.Equal(2, model.AllHostMessages.Count);
        Assert.Contains("Bot started", model.LatestHostMessage);
        model.SelectedHost = new HostItemViewModel(registry.GetHost("game")!);
        Assert.Equal("Players online", Assert.Single(model.HostMessages).Message);
        model.SelectedCategory = "Games";
        Assert.Equal("Game", Assert.Single(model.AllHostMessages).HostName);
        model.SelectedEventPeriod = "Last hour";
        Assert.Empty(model.AllHostMessages);
        model.ShowHostMessagesCommand.Execute(null);
        Assert.True(model.IsEventsSection);
        Assert.Empty(registry.GetCommandHistory("game"));
        Assert.Empty(registry.GetCommandHistory("bot"));
    });

    private static void WithRegistry(bool persistent, Action<HostRegistry, MessageClock, SqlitePanelStore?> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var clock = new MessageClock();
        try
        {
            using var store = persistent ? new SqlitePanelStore(Path.Combine(directory, "panel.db"), timeProvider: clock) : null;
            test(new HostRegistry(store, clock), clock, store);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private sealed class MessageClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
