using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ManagedServiceRecoveryTests
{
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
