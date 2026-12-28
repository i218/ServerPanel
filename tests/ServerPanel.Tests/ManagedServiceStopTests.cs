using System.Diagnostics;
using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ManagedServiceStopTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConsoleProcessStopsWithoutWaitingForWindowTimeout(bool forceStop)
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = CreateDirectory();
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            var profile = manager.AddExecutable(executable);
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"",
                directory, "Tests", true, 3, "", forceStop, 120);
            manager.Start(profile.Id);
            try
            {
                var watch = Stopwatch.StartNew();
                manager.Stop(profile.Id);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
                Assert.False(Assert.Single(manager.GetServices()).IsRunning);
                Assert.Null(Assert.Single(store.LoadManagedServices()).ProcessId);
                Assert.Contains(manager.GetEvents(profile.Id), item => item.Kind == "Stopping" &&
                    item.Message.Contains(forceStop ? "Terminating" : "No main window"));
                Assert.DoesNotContain(manager.GetEvents(profile.Id), item => item.Kind == "Recovery");
            }
            finally { manager.Stop(profile.Id); }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(15, 15)]
    [InlineData(999, 120)]
    public void StopSettingsPersistAndTimeoutIsBounded(int requested, int expected)
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "panel.db");
        try
        {
            using (var store = new SqlitePanelStore(path))
            {
                store.SaveManagedService(new ManagedServiceProfile("test", "Test", "test.exe", "", directory,
                    DateTimeOffset.UtcNow, ForceStop: true, StopTimeoutSeconds: requested));
            }
            using var restored = new SqlitePanelStore(path);
            var profile = Assert.Single(restored.LoadManagedServices());
            Assert.True(profile.ForceStop);
            Assert.Equal(expected, profile.StopTimeoutSeconds);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public void V5MigrationPreservesProfileAndUsesCompatibleStopDefaults()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "panel.db");
        try
        {
            using (var store = new SqlitePanelStore(path))
                store.SaveManagedService(new ManagedServiceProfile("test", "Test", "test.exe", "--flag", directory,
                    DateTimeOffset.UtcNow, Category: "Bots", AutoRestart: true));
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    DROP TABLE host_messages;
                    DROP TABLE latest_output;
                    ALTER TABLE hosts DROP COLUMN session_id;
                    ALTER TABLE host_commands DROP COLUMN expires_at_utc;
                    ALTER TABLE host_commands DROP COLUMN target_session_id;
                    ALTER TABLE managed_services DROP COLUMN force_stop;
                    ALTER TABLE managed_services DROP COLUMN stop_timeout_seconds;
                    ALTER TABLE managed_services DROP COLUMN environment_json;
                    ALTER TABLE managed_services DROP COLUMN start_at_login;
                    ALTER TABLE host_commands DROP COLUMN input;
                    ALTER TABLE managed_services DROP COLUMN console_input_enabled;
                    ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=5;
                    """;
                command.ExecuteNonQuery();
            }
            using var migrated = new SqlitePanelStore(path);
            var profile = Assert.Single(migrated.LoadManagedServices());
            Assert.Equal("--flag", profile.Arguments);
            Assert.Equal("Bots", profile.Category);
            Assert.True(profile.AutoRestart);
            Assert.False(profile.ForceStop);
            Assert.Equal(3, profile.StopTimeoutSeconds);
            Assert.Single(Directory.GetFiles(Path.Combine(directory, "backups"), "*.db"));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static string CreateDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
