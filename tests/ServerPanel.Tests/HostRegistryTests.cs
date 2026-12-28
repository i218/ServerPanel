using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class HostRegistryTests
{
    [Fact]
    public void HeartbeatRegistersHostAndNormalizesMetrics()
    {
        var registry = new HostRegistry();

        var host = registry.RecordHeartbeat("web-01", new HeartbeatRequest(
            "Public website", CpuPercent: 140, MemoryMb: -2, ErrorRatePercent: double.NaN));

        Assert.Equal("web-01", host.Id);
        Assert.Equal(100, host.CpuPercent);
        Assert.Equal(0, host.MemoryMb);
        Assert.Equal(0, host.ErrorRatePercent);
        Assert.Single(registry.GetHosts());
    }

    [Fact]
    public void HeartbeatPublishesGlobalEventAfterHostIsStored()
    {
        var registry = new HostRegistry();
        HostHeartbeatEventArgs? received = null;
        registry.HeartbeatRecorded += (_, eventArgs) =>
        {
            received = eventArgs;
            Assert.Same(eventArgs.Host, registry.GetHost(eventArgs.Host.Id));
        };

        var host = registry.RecordHeartbeat("events-api", new HeartbeatRequest("Events API"));

        Assert.NotNull(received);
        Assert.Same(host, received.Host);
    }

    [Fact]
    public void CommandCanBePolledOnlyOnce()
    {
        var registry = new HostRegistry();
        registry.RecordHeartbeat("api", new HeartbeatRequest("API"));

        registry.EnqueueCommand("api", "restart");

        var command = Assert.Single(registry.DequeueCommands("api"));
        Assert.Equal("restart", command.Action);
        Assert.Empty(registry.DequeueCommands("api"));
    }

    [Fact]
    public void UnsupportedCommandIsRejected()
    {
        var registry = new HostRegistry();
        registry.RecordHeartbeat("worker", new HeartbeatRequest("Worker"));

        var exception = Assert.Throws<ArgumentException>(() => registry.EnqueueCommand("worker", "delete"));

        Assert.Contains("start-tree, stop-tree, or restart-tree", exception.Message);
    }
}
