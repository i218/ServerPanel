using Microsoft.Data.Sqlite;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ForceStopHoldTests
{
    private static readonly ForceStopTarget Target = new("service", 123, DateTimeOffset.UnixEpoch);

    [Fact]
    public void RequiresFiveMonotonicSecondsAndCompletesExactlyOnce()
    {
        var clock = new HoldClock();
        var hold = new ForceStopHold(clock);
        hold.Begin(Target);
        Assert.Equal(5, hold.RemainingSeconds);
        clock.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Equal(1, hold.RemainingSeconds);
        Assert.Null(hold.Update(Target, true));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(Target, hold.Update(Target, true));
        Assert.Null(hold.Target);
        Assert.Null(hold.Update(Target, true));
    }

    [Fact]
    public void ReleaseAndRepressRequireANewFullCountdown()
    {
        var clock = new HoldClock();
        var hold = new ForceStopHold(clock);
        hold.Begin(Target);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Null(hold.Update(Target, false));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(hold.Update(Target, true));
        hold.Begin(Target);
        Assert.Equal(5, hold.RemainingSeconds);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Null(hold.Update(Target, true));
        hold.Cancel();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(hold.Update(Target, true));
    }

    [Theory]
    [InlineData("other", 123, 0)]
    [InlineData("service", 456, 0)]
    [InlineData("service", 123, 1)]
    public void SelectionPidOrStartChangeCancelsEvenAtDeadline(string id, int pid, int seconds)
    {
        var clock = new HoldClock();
        var hold = new ForceStopHold(clock);
        hold.Begin(Target);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Null(hold.Update(new ForceStopTarget(id, pid, Target.StartedUtc.AddSeconds(seconds)), true));
        Assert.Null(hold.Target);
        Assert.Null(hold.Update(Target, true));
    }

    [Fact]
    public void WallClockJumpCannotCompleteHold()
    {
        var clock = new HoldClock();
        var hold = new ForceStopHold(clock);
        hold.Begin(Target);
        clock.WallClock = clock.WallClock.AddDays(2);
        Assert.Null(hold.Update(Target, true));
        Assert.Equal(5, hold.RemainingSeconds);
    }

    [Fact]
    public async Task ForceStopRejectsStaleIdentityAndDoesNotChangeProfileOrRestart()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var profile = manager.AddExecutable(executable);
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory,
                "Tests", true, 3, "", false, 120);
            manager.Start(profile.Id);
            try
            {
                var running = Assert.Single(manager.GetServices());
                var target = new ForceStopTarget(profile.Id, running.ProcessId!.Value, running.Profile.ProcessStartedUtc!.Value);
                Assert.False(manager.ForceStop(target with { ProcessId = -1 }));
                Assert.False(manager.ForceStop(target with { StartedUtc = target.StartedUtc.AddSeconds(1) }));
                Assert.True(Assert.Single(manager.GetServices()).IsRunning);
                Assert.DoesNotContain(manager.GetEvents(profile.Id), item => item.Kind == "ForceStop");
                Assert.True(manager.ForceStop(target));
                Assert.False(manager.ForceStop(target));
                Assert.False(Assert.Single(manager.GetServices()).IsRunning);
                var saved = Assert.Single(store.LoadManagedServices());
                Assert.False(saved.ForceStop);
                Assert.Equal(120, saved.StopTimeoutSeconds);
                Assert.Null(saved.ProcessId);
                Assert.Single(manager.GetEvents(profile.Id), item => item.Kind == "ForceStop");
                Assert.Contains(manager.GetEvents(profile.Id), item => item.Kind == "Stopping" && item.Message == "Terminating the process tree");
                await Task.Delay(2500);
                Assert.DoesNotContain(manager.GetEvents(profile.Id), item => item.Kind == "Recovery");
            }
            finally { manager.Stop(profile.Id); }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, true); }
    }

    private sealed class HoldClock : TimeProvider
    {
        private long _timestamp;
        public DateTimeOffset WallClock { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => WallClock;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
    }
}
