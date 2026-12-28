using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class WindowsLoginStartupTests
{
    [Fact]
    public void RegistrationIsExplicitReversibleAndKeepsConfiguration()
    {
        var directory = CreateDirectory();
        try
        {
            var executable = Path.Combine(directory, "ServerPanel.App.exe");
            File.WriteAllBytes(executable, []); // Never execute this registration fixture.
            var configuration = new PanelConfiguration(Path.Combine(directory, "data base.db"), 0, 45);
            var entry = new MemoryEntry();
            var settings = new WindowsLoginStartup(entry, executable, configuration);
            Assert.False(settings.IsEnabled);
            Assert.Null(entry.Command);
            settings.Apply(true);
            Assert.True(settings.IsEnabled);
            Assert.Contains($"\"{configuration.DatabasePath}\" 0 45", entry.Command);
            settings.Apply(true);
            Assert.Equal(2, entry.Writes);
            settings.Apply(false);
            Assert.False(settings.IsEnabled);
            Assert.Null(entry.Command);
            settings.Apply(false);
            Assert.Equal(1, entry.Deletes);
            Assert.Equal(configuration, WindowsLoginStartup.ParseArguments([
                "--windows-login", configuration.DatabasePath, "0", "45"]));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ForeignEntryAndInvalidExecutableAreNotChanged()
    {
        var entry = new MemoryEntry { Command = "other.exe" };
        var settings = new WindowsLoginStartup(entry, "missing.exe", new PanelConfiguration(Path.GetFullPath("test.db"), 5088, 30));
        Assert.Throws<InvalidOperationException>(() => settings.Apply(false));
        Assert.Throws<InvalidOperationException>(() => settings.Apply(true));
        Assert.Equal("other.exe", entry.Command);
        entry.Command = null;
        Assert.Throws<InvalidOperationException>(() => settings.Apply(true));
        Assert.Null(entry.Command);
        Assert.Equal(0, entry.Writes);
    }

    [Theory]
    [InlineData("-1", "30")]
    [InlineData("65536", "30")]
    [InlineData("5088", "0")]
    [InlineData("5088", "3651")]
    public void InvalidLoginConfigurationIsRejected(string port, string retention) =>
        Assert.Throws<ArgumentException>(() => WindowsLoginStartup.ParseArguments([
            "--windows-login", Path.GetFullPath("test.db"), port, retention]));

    [Fact]
    public void InstanceLeasePreventsConcurrentPanelAndReleasesOnExit()
    {
        var name = "ServerPanel-Test-" + Guid.NewGuid().ToString("N");
        using (var first = PanelInstanceLease.TryAcquire(name))
        {
            Assert.NotNull(first);
            var acquired = true;
            var thread = new Thread(() =>
            {
                using var second = PanelInstanceLease.TryAcquire(name);
                acquired = second is not null;
            });
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
            Assert.False(acquired);
        }
        using var later = PanelInstanceLease.TryAcquire(name);
        Assert.NotNull(later);
    }

    [Fact]
    public async Task LoginStartsOnlySelectedProfilesAndReattachesWithoutDuplicate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = CreateDirectory();
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            string activeId;
            string disabledId;
            int? pid;
            using (var manager = new ManagedServiceManager(store))
            {
                var active = manager.AddExecutable(PowerShellPath());
                activeId = active.Id;
                var disabled = manager.AddExecutable(PowerShellPath());
                disabledId = disabled.Id;
                var missing = new ManagedServiceProfile("bad", "Missing executable", Path.Combine(directory, "missing.exe"), "", directory,
                    DateTimeOffset.UtcNow, StartAtLogin: true);
                store.SaveManagedService(missing);
                manager.UpdateLaunchSettings(activeId, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory,
                    "Tests", false, 3, "", true, startAtLogin: true);
                manager.UpdateLaunchSettings(disabledId, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory,
                    "Tests", false, 3, "", true);
                Assert.All(manager.GetServices(), item => Assert.False(item.IsRunning));
                manager.StartLoginServices();
                pid = manager.GetServices().Single(item => item.Profile.Id == activeId).ProcessId;
                Assert.NotNull(pid);
                Assert.False(manager.GetServices().Single(item => item.Profile.Id == disabledId).IsRunning);
                Assert.Contains(manager.GetEvents("bad"), item => item.Message.StartsWith("Windows login startup failed"));
            }
            using var reattached = new ManagedServiceManager(store);
            try
            {
                reattached.StartLoginServices();
                await Task.Delay(100);
                Assert.Equal(pid, reattached.GetServices().Single(item => item.Profile.Id == activeId).ProcessId);
                Assert.Single(reattached.GetEvents(activeId), item => item.Kind == "Started");
                Assert.False(reattached.GetServices().Single(item => item.Profile.Id == disabledId).IsRunning);
            }
            finally { reattached.Stop(activeId); }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public void V7MigrationDisablesLoginAndBackupPreservesExplicitFlag()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "panel.db");
        try
        {
            using (var store = new SqlitePanelStore(path))
                store.SaveManagedService(new ManagedServiceProfile("test", "Test", "test.exe", "", directory,
                    DateTimeOffset.UtcNow, ForceStop: true, StartAtLogin: true));
            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE managed_services DROP COLUMN console_input_enabled; ALTER TABLE host_commands DROP COLUMN input; DROP TABLE latest_output; ALTER TABLE hosts DROP COLUMN session_id; ALTER TABLE host_commands DROP COLUMN expires_at_utc; ALTER TABLE host_commands DROP COLUMN target_session_id; DROP TABLE host_messages; ALTER TABLE managed_services DROP COLUMN start_at_login; ALTER TABLE hosts DROP COLUMN parent_id; ALTER TABLE hosts DROP COLUMN supports_branch_control; PRAGMA user_version=7;";
                command.ExecuteNonQuery();
            }
            var backup = Path.Combine(directory, "backup.db");
            using (var migrated = new SqlitePanelStore(path))
            {
                var profile = Assert.Single(migrated.LoadManagedServices());
                Assert.False(profile.StartAtLogin);
                Assert.True(profile.ForceStop);
                Assert.Single(Directory.GetFiles(Path.Combine(directory, "backups"), "*.db"));
                migrated.SaveManagedService(profile with { StartAtLogin = true });
                migrated.CreateBackup(backup);
            }
            var destination = Path.Combine(directory, "restored.db");
            SqlitePanelStore.RestoreToNewDatabase(backup, destination);
            using var restored = new SqlitePanelStore(destination);
            Assert.True(Assert.Single(restored.LoadManagedServices()).StartAtLogin);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private sealed class MemoryEntry : ILoginStartupEntry
    {
        public string? Command { get; set; }
        public int Writes { get; private set; }
        public int Deletes { get; private set; }
        public string? Read() => Command;
        public void Write(string command) { Command = command; Writes++; }
        public void Delete() { Command = null; Deletes++; }
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
    private static string PowerShellPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");
}
