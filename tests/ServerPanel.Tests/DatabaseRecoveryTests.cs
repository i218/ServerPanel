using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class DatabaseRecoveryTests
{
    [Fact]
    public void InvalidBackupDoesNotPublishDestination()
    {
        var directory = CreateDirectory();
        try
        {
            var source = Path.Combine(directory, "invalid.db");
            using (var connection = new SqliteConnection($"Data Source={source};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE unrelated(id INTEGER); PRAGMA user_version=1;";
                command.ExecuteNonQuery();
            }
            var destination = Path.Combine(directory, "destination.db");
            Assert.Throws<SqliteException>(() => SqlitePanelStore.RestoreToNewDatabase(source, destination));
            Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(directory, "*.restoring*"));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public void OnlineBackupRestoresDataAndClearsProcessIdentity()
    {
        var directory = CreateDirectory();
        try
        {
            var backup = Path.Combine(directory, "backup.db");
            using (var store = new SqlitePanelStore(Path.Combine(directory, "source.db")))
            {
                var registry = new HostRegistry(store);
                registry.RecordHeartbeat("bot", new HeartbeatRequest("Bot", Category: "Bots"));
                registry.EnqueueCommand("bot", "restart");
                store.SaveManagedService(new ManagedServiceProfile("local", "Local", "app.exe", "", directory,
                    DateTimeOffset.UtcNow, 123, DateTimeOffset.UtcNow, "Bots", true));
                store.AddManagedServiceEvent(new ManagedServiceEvent("event", "local", "Started", "Started", DateTimeOffset.UtcNow));
                store.CreateBackup(backup);
                registry.RecordHeartbeat("later", new HeartbeatRequest("Later"));
                Assert.Throws<IOException>(() => store.CreateBackup(backup));
            }
            var restoredPath = Path.Combine(directory, "restored.db");
            SqlitePanelStore.RestoreToNewDatabase(backup, restoredPath);
            using var restored = new SqlitePanelStore(restoredPath);
            Assert.Equal("Bots", Assert.Single(restored.LoadHosts()).Category);
            Assert.Single(restored.GetHeartbeatHistory("bot", 10));
            Assert.Single(restored.GetCommandHistory("bot", 10));
            Assert.Single(restored.GetManagedServiceEvents(null, 10));
            Assert.Null(Assert.Single(restored.LoadManagedServices()).ProcessId);
            Assert.Throws<IOException>(() => SqlitePanelStore.RestoreToNewDatabase(backup, restoredPath));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public void OlderSchemasMigrateWithoutLosingHostsAndCommands(int version)
    {
        var directory = CreateDirectory();
        try
        {
            var path = Path.Combine(directory, "old.db");
            using (var store = new SqlitePanelStore(path))
            {
                var registry = new HostRegistry(store);
                registry.RecordHeartbeat("old", new HeartbeatRequest("Old host"));
                registry.EnqueueCommand("old", "stop");
            }
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE managed_services DROP COLUMN console_input_enabled; DROP TABLE latest_output;";
                command.ExecuteNonQuery();
                if (version <= 9)
                {
                    command.CommandText = "ALTER TABLE hosts DROP COLUMN session_id; ALTER TABLE host_commands DROP COLUMN expires_at_utc; ALTER TABLE host_commands DROP COLUMN target_session_id;";
                    command.ExecuteNonQuery();
                }
                if (version <= 8)
                {
                    command.CommandText = "DROP TABLE host_messages;";
                    command.ExecuteNonQuery();
                }
                if (version <= 7)
                {
                    command.CommandText = "ALTER TABLE managed_services DROP COLUMN start_at_login;";
                    command.ExecuteNonQuery();
                }
                if (version <= 6)
                {
                    command.CommandText = "ALTER TABLE managed_services DROP COLUMN environment_json;";
                    command.ExecuteNonQuery();
                }
                if (version <= 5)
                {
                    command.CommandText = "ALTER TABLE managed_services DROP COLUMN force_stop; ALTER TABLE managed_services DROP COLUMN stop_timeout_seconds;";
                    command.ExecuteNonQuery();
                }
                if (version <= 4)
                {
                    command.CommandText = """
                    ALTER TABLE hosts DROP COLUMN category;
                    ALTER TABLE managed_services DROP COLUMN category;
                    ALTER TABLE managed_services DROP COLUMN auto_restart;
                    ALTER TABLE managed_services DROP COLUMN max_restart_attempts;
                    ALTER TABLE managed_services DROP COLUMN health_check_url;
                    """;
                    command.ExecuteNonQuery();
                }
                if (version <= 3)
                {
                    command.CommandText = "DROP TABLE managed_service_events;";
                    command.ExecuteNonQuery();
                }
                if (version <= 2)
                {
                    command.CommandText = "ALTER TABLE managed_services DROP COLUMN process_id; ALTER TABLE managed_services DROP COLUMN process_started_utc;";
                    command.ExecuteNonQuery();
                }
                if (version == 1)
                {
                    command.CommandText = "DROP TABLE managed_services;";
                    command.ExecuteNonQuery();
                    foreach (var column in new[] { "status", "lease_expires_at_utc", "lease_token", "acknowledged_at_utc", "succeeded", "result" })
                    {
                        command.CommandText = $"ALTER TABLE host_commands DROP COLUMN {column};";
                        command.ExecuteNonQuery();
                    }
                }
                command.CommandText = $"ALTER TABLE host_commands DROP COLUMN input; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version={version};";
                command.ExecuteNonQuery();
            }
            using var migrated = new SqlitePanelStore(path);
            Assert.Equal("Old host", Assert.Single(migrated.LoadHosts()).Name);
            Assert.Equal("Other", Assert.Single(migrated.LoadHosts()).Category);
            Assert.Single(migrated.GetHeartbeatHistory("old", 10));
            if (version <= 9)
            {
                Assert.Empty(migrated.LeaseCommands("old", TimeSpan.FromSeconds(30)));
                Assert.Equal("Expired", Assert.Single(migrated.GetCommandHistory("old", 10)).Status);
            }
            else Assert.Single(migrated.LeaseCommands("old", TimeSpan.FromSeconds(30)));
            Assert.Empty(migrated.LoadManagedServices());
            Assert.Single(Directory.GetFiles(Path.Combine(directory, "backups"), "*.db"));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
