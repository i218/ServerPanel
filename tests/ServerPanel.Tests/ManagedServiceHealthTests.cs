using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ManagedServiceHealthTests
{
    [Fact]
    public async Task BackgroundMonitorWorksWithoutGuiRefresh()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build();
        server.MapGet("/health", () => Results.StatusCode(503));
        await server.StartAsync();
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var profile = manager.AddExecutable(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"));
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 60\"", directory,
                "Tests", false, 3, server.Urls.Single() + "/health");
            var alerted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            manager.AttentionRequired += (_, message) => alerted.TrySetResult(message);
            manager.Start(profile.Id);
            try
            {
                manager.StartMonitoring();
                manager.StartMonitoring(); // Idempotent; no window or GetServices() poll is required.
                Assert.Contains("Unhealthy", await alerted.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            }
            finally { manager.Stop(profile.Id); }
        }
        finally { await server.StopAsync(); Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task HealthAlertsOnlyOnTransitionAndStopsWithProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build();
        var healthy = 1;
        server.MapGet("/health", () => Volatile.Read(ref healthy) == 1 ? Results.Ok() : Results.StatusCode(503));
        await server.StartAsync();
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            var profile = manager.AddExecutable(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"));
            manager.UpdateLaunchSettings(profile.Id, "-NoProfile -Command \"Start-Sleep -Seconds 90\"", directory,
                "Tests", false, 3, server.Urls.Single() + "/health");
            var alerts = 0;
            manager.AttentionRequired += (_, _) => Interlocked.Increment(ref alerts);
            manager.Start(profile.Id);
            try
            {
                await WaitForStatus(manager, "Healthy");
                Volatile.Write(ref healthy, 0);
                await WaitForStatus(manager, "Unhealthy");
                Assert.Equal(1, Volatile.Read(ref alerts));
                await Task.Delay(11000);
                await WaitForStatus(manager, "Unhealthy");
                Assert.Equal(1, Volatile.Read(ref alerts));
                Volatile.Write(ref healthy, 1);
                await WaitForStatus(manager, "Healthy");
                Volatile.Write(ref healthy, 0);
                await WaitForStatus(manager, "Unhealthy");
                Assert.Equal(2, Volatile.Read(ref alerts));
            }
            finally { manager.Stop(profile.Id); }
            Assert.False(Assert.Single(manager.GetServices()).IsRunning);
        }
        finally { await server.StopAsync(); Directory.Delete(directory, true); }
    }

    private static async Task WaitForStatus(ManagedServiceManager manager, string status)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (!Assert.Single(manager.GetServices()).Status.StartsWith(status, StringComparison.Ordinal) &&
               DateTimeOffset.UtcNow < deadline)
            await Task.Delay(100);
        Assert.StartsWith(status, Assert.Single(manager.GetServices()).Status);
    }
}
