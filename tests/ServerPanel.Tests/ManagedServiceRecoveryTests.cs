using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ManagedServiceRecoveryTests
{
    [Fact]
    public async Task RecoveryStopsAtConfiguredLimit()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var profile = manager.AddExecutable(PowerShellPath());
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"exit 7\"", directory, "Tests", true, 1, "");
            manager.Start(profile.Id);
            await Until(() => manager.GetEvents(profile.Id).Any(item => item.Message.Contains("stopped after 1")));
            Assert.Equal(2, manager.GetEvents(profile.Id).Count(item => item.Kind == "Started"));
            Assert.Equal(2, manager.GetEvents(profile.Id).Count(item => item.Kind == "Exited"));
            Assert.False(Assert.Single(manager.GetServices()).IsRunning);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task RestartDuringDelayDoesNotLaunchAnExtraProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var profile = manager.AddExecutable(PowerShellPath());
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"exit 7\"", directory, "Tests", true, 3, "");
            manager.Start(profile.Id);
            await Until(() => manager.GetEvents(profile.Id).Any(item => item.Kind == "Recovery"));
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory, "Tests", true, 3, "");
            manager.Restart(profile.Id);
            try
            {
                var pid = Assert.Single(manager.GetServices()).ProcessId;
                await Task.Delay(2500);
                Assert.Equal(pid, Assert.Single(manager.GetServices()).ProcessId);
                Assert.Equal(2, manager.GetEvents(profile.Id).Count(item => item.Kind == "Started"));
            }
            finally { manager.Stop(profile.Id); }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void PanelRestartReattachesAndManualStopDoesNotAlert()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Exception? originalFailure = null;
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            string id;
            int? pid;
            using (var first = new ManagedServiceManager(store))
            {
                var profile = first.AddExecutable(PowerShellPath());
                id = profile.Id;
                first.UpdateLaunchSettings(id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory, "Tests", true, 3, "");
                first.Start(id);
                pid = Assert.Single(first.GetServices()).ProcessId;
            }
            using var second = new ManagedServiceManager(store);
            var alerts = 0;
            second.AttentionRequired += (_, _) => Interlocked.Increment(ref alerts);
            try { Assert.Equal(pid, Assert.Single(second.GetServices()).ProcessId); }
            finally { second.Stop(id); }
            Assert.Equal(0, alerts);
            Assert.False(Assert.Single(second.GetServices()).IsRunning);
        }
        catch (Exception exception) { originalFailure = exception; throw; }
        finally
        {
            try { Directory.Delete(directory, true); }
            catch (IOException cleanup) when (originalFailure is not null) { throw new AggregateException(originalFailure, cleanup); }
        }
    }

    private static string PowerShellPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (!condition() && DateTimeOffset.UtcNow < deadline) await Task.Delay(50);
        Assert.True(condition(), "Expected process transition did not occur before the deadline.");
    }

    [Fact]
    public async Task StopCancelsPendingRecovery()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            var profile = manager.AddExecutable(executable);
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"exit 7\"", directory,
                "Tests", true, 3, "");
            manager.Start(profile.Id);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (!manager.GetEvents(profile.Id).Any(item => item.Kind == "Recovery") &&
                   DateTimeOffset.UtcNow < deadline)
                await Task.Delay(50);
            Assert.Contains(manager.GetEvents(profile.Id), item => item.Kind == "Recovery");
            manager.Stop(profile.Id);
            await Task.Delay(2500);
            Assert.Single(manager.GetEvents(profile.Id), item => item.Kind == "Started");
            Assert.False(Assert.Single(manager.GetServices()).IsRunning);
        }
        finally { Directory.Delete(directory, true); }
    }
}
