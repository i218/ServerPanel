using Microsoft.Data.Sqlite;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.Tests;

public sealed class EventPeriodTests
{
    [Fact]
    public void DatabaseAppliesUtcPeriodAndServiceBeforeLimit()
    {
        var directory = CreateDirectory();
        var now = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"), timeProvider: new ManualTimeProvider(now));
            Add(store, "before", "bot", now.AddHours(-1).AddTicks(-1));
            Add(store, "start", "bot", now.AddHours(-1));
            Add(store, "inside", "bot", now.AddMinutes(-20));
            Add(store, "end", "bot", now);
            for (var index = 0; index < 150; index++)
                Add(store, $"future{index}", "bot", now.AddMinutes(index + 1));
            Add(store, "other", "site", now.AddMinutes(-10));
            var start = now.AddHours(-1).ToOffset(TimeSpan.FromHours(2));
            var end = now.ToOffset(TimeSpan.FromHours(-5));
            Assert.Equal(new[] { "inside", "start" }, store.GetManagedServiceEvents("BOT", 2, start, end).Select(item => item.Id));
            Assert.Equal(new[] { "other", "inside", "start" }, store.GetManagedServiceEvents(null, 3, start, end).Select(item => item.Id));
            Assert.Single(store.GetManagedServiceEvents("bot", 1, start, end));
            Assert.Equal("inside", Assert.Single(store.GetManagedServiceEvents("bot", 0, start, end)).Id);
            Assert.Throws<ArgumentException>(() => store.GetManagedServiceEvents(null, 10, end, start));
            Assert.Throws<ArgumentException>(() => store.GetManagedServiceEvents(null, 10, end, end));
            Assert.Equal(155, store.GetManagedServiceEvents(null, 1000).Count);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("Last hour", 1)]
    [InlineData("Last 24 hours", 2)]
    [InlineData("Last 7 days", 3)]
    [InlineData("All retained history", 5)]
    public void ViewModelPeriodAppliesToFeedAndSelectedService(string period, int expectedCount)
    {
        var directory = CreateDirectory();
        var now = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(now);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"), timeProvider: time);
            store.SaveManagedService(new ManagedServiceProfile("bot", "Bot", "unused.exe", "", directory, now, Category: "Bots"));
            Add(store, "old", "bot", now.AddDays(-8));
            Add(store, "week", "bot", now.AddDays(-2));
            Add(store, "day", "bot", now.AddHours(-2));
            Add(store, "hour", "bot", now.AddMinutes(-30));
            Add(store, "future", "bot", now.AddHours(1));
            using var manager = new ManagedServiceManager(store);
            using var model = new MainWindowViewModel(new HostRegistry(store, time), manager,
                startStatusTimer: false, timeProvider: time);
            model.SelectedManagedService = Assert.Single(model.ManagedServices);
            model.SelectedEventPeriod = period;
            Assert.Equal(expectedCount, model.AllManagedServiceEvents.Count);
            Assert.Equal(expectedCount, model.ManagedServiceEvents.Count);
            Assert.Equal(model.AllManagedServiceEvents.Select(item => item.Message), model.ManagedServiceEvents.Select(item => item.Message));
            model.ApplicationSearch = "not-found";
            Assert.Empty(model.AllManagedServiceEvents);
            Assert.Empty(model.ManagedServiceEvents);
            model.ApplicationSearch = "Bot";
            Assert.Equal(expectedCount, model.AllManagedServiceEvents.Count);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    [Fact]
    public void RollingPeriodUsesCurrentClockOnRefreshAndDoesNotDeleteHistory()
    {
        var directory = CreateDirectory();
        var now = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);
        var time = new ManualTimeProvider(now);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"), timeProvider: time);
            Add(store, "hour", "removed", now.AddMinutes(-30));
            using var manager = new ManagedServiceManager(store);
            using var model = new MainWindowViewModel(new HostRegistry(store, time), manager,
                startStatusTimer: false, timeProvider: time);
            model.SelectedEventPeriod = "Last hour";
            Assert.Single(model.AllManagedServiceEvents);
            time.Advance(TimeSpan.FromHours(2));
            model.ApplicationSearch = "removed"; // Same refresh path as the automatic status timer.
            Assert.Empty(model.AllManagedServiceEvents);
            model.SelectedEventPeriod = "All retained history";
            Assert.Single(model.AllManagedServiceEvents);
            Assert.Single(store.GetManagedServiceEvents(null, 10));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private static void Add(SqlitePanelStore store, string id, string serviceId, DateTimeOffset recorded) =>
        store.AddManagedServiceEvent(new ManagedServiceEvent(id, serviceId, "Test", id, recorded));

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
