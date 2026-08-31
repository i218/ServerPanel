using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class SqlitePanelStoreTests
{
    [Fact]
    public void HostsHistoryAndPendingCommandsSurviveRestart()
    {
        var testDirectory = CreateTestDirectory();
        var databasePath = Path.Combine(testDirectory, "serverpanel.db");

        try
        {
            using (var firstStore = new SqlitePanelStore(databasePath))
            {
                var firstRegistry = new HostRegistry(firstStore);
                firstRegistry.RecordHeartbeat("web", new HeartbeatRequest("Website", CpuPercent: 10, MemoryMb: 200));
                firstRegistry.RecordHeartbeat("web", new HeartbeatRequest("Website", CpuPercent: 35, MemoryMb: 240));
                firstRegistry.EnqueueCommand("web", "restart");
            }

            using (var secondStore = new SqlitePanelStore(databasePath))
            {
                var secondRegistry = new HostRegistry(secondStore);
                var restored = Assert.Single(secondRegistry.GetHosts());
                Assert.Equal(35, restored.CpuPercent);
                Assert.Equal(2, secondRegistry.GetHeartbeatHistory("web").Count);
                Assert.Equal("restart", Assert.Single(secondRegistry.DequeueCommands("web")).Action);
            }

            using (var thirdStore = new SqlitePanelStore(databasePath))
            {
                var thirdRegistry = new HostRegistry(thirdStore);
                Assert.Empty(thirdRegistry.DequeueCommands("web"));
                var storage = thirdRegistry.GetStorageInfo();
                Assert.Equal("SQLite", storage.Provider);
                Assert.Equal(2, storage.StoredHeartbeatSamples);
                Assert.Equal(0, storage.PendingCommands);
            }
        }
        finally
        {
            Directory.Delete(testDirectory, recursive: true);
        }
    }

    [Fact]
    public void StartupPrunesHistoryOlderThanRetentionWindow()
    {
        var testDirectory = CreateTestDirectory();
        var databasePath = Path.Combine(testDirectory, "serverpanel.db");
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        try
        {
            using (var firstStore = new SqlitePanelStore(databasePath, retentionDays: 30, time))
            {
                var registry = new HostRegistry(firstStore, time);
                registry.RecordHeartbeat("worker", new HeartbeatRequest("Worker"));
            }

            time.Advance(TimeSpan.FromDays(31));
            using var secondStore = new SqlitePanelStore(databasePath, retentionDays: 30, time);
            var restored = new HostRegistry(secondStore, time);
            Assert.Single(restored.GetHosts());
            Assert.Empty(restored.GetHeartbeatHistory("worker"));
        }
        finally
        {
            Directory.Delete(testDirectory, recursive: true);
        }
    }

    private static string CreateTestDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan duration) => _utcNow += duration;
    }
}
