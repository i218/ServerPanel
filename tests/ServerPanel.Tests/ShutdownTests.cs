using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class ShutdownTests
{
    [Fact]
    public async Task HeadlessSessionsAlwaysHaveAWorkerToJoin()
    {
        for (var i = 0; i < 25; i++)
        {
            await using var session = UiTestSession.Start();
            await session.Dispatch(() => Assert.True(Avalonia.Threading.Dispatcher.UIThread.CheckAccess()), CancellationToken.None);
        }
    }

    [Fact]
    public async Task RepeatedExitDrainsOnceAndKeepsUiResponsive()
    {
        await using var session = UiTestSession.Start();
        await session.Dispatch<bool>(async () =>
        {
            var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var quiesced = 0;
            var finished = 0;
            var cleanups = 0;
            var errors = new ConcurrentQueue<Exception>();
            var coordinator = new PanelShutdownCoordinator(
                async action => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action),
                () => { Assert.True(Avalonia.Threading.Dispatcher.UIThread.CheckAccess()); quiesced++; },
                async () =>
                {
                    Assert.False(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
                    Interlocked.Increment(ref cleanups);
                    draining.SetResult();
                    await release.Task;
                },
                () => { Assert.True(Avalonia.Threading.Dispatcher.UIThread.CheckAccess()); finished++; },
                errors.Enqueue);
            var first = coordinator.RequestAsync();
            await draining.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                Assert.Same(first, coordinator.RequestAsync());
                Assert.True(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
                Assert.Equal(1, quiesced);
                Assert.Equal(0, finished);
            }
            finally { release.TrySetResult(); }
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, cleanups);
            Assert.Equal(1, finished);
            Assert.Empty(errors);
            return true;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ExitFinishesEvenWhenCleanupOrDiagnosticsFail()
    {
        var finished = false;
        var coordinator = new PanelShutdownCoordinator(
            action => { action(); return Task.CompletedTask; },
            () => throw new InvalidOperationException("UI cleanup"),
            () => throw new InvalidOperationException("API cleanup"),
            () => finished = true,
            _ => throw new InvalidOperationException("diagnostics"));
        await coordinator.RequestAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(finished);
    }

    [Fact]
    public async Task ExitDeadlineDoesNotWaitForStalledCleanup()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new ConcurrentQueue<Exception>();
        var finished = false;
        var coordinator = new PanelShutdownCoordinator(
            action => { action(); return Task.CompletedTask; }, () => { },
            () => release.Task, () => finished = true, errors.Enqueue, TimeSpan.FromMilliseconds(100));
        try
        {
            await coordinator.RequestAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(finished);
            Assert.IsType<TimeoutException>(Assert.Single(errors));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ApiDisposalIsConcurrentSafeAndPreventsRestart()
    {
        var server = new PanelApiServer(new HostRegistry(), 0);
        await server.StartAsync();
        await Task.WhenAll(server.DisposeAsync().AsTask(), server.DisposeAsync().AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => server.StartAsync());
    }

    [Fact]
    public async Task IncompleteRequestCannotKeepApiAliveIndefinitely()
    {
        var server = new PanelApiServer(new HostRegistry(), 0);
        await server.StartAsync();
        using var connection = new TcpClient();
        try
        {
            await connection.ConnectAsync("127.0.0.1", new Uri(server.ListeningAddress!).Port);
            await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                "POST /api/hosts/test/heartbeat HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{\"name\":\""));
            await Task.Delay(100);
            await server.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(server.ListeningAddress);
        }
        finally
        {
            connection.Dispose();
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task ApiShutdownDoesNotRequireTheCallersUiContext()
    {
        var server = new PanelApiServer(new HostRegistry(), 0);
        await server.StartAsync();
        using var connection = new TcpClient();
        await connection.ConnectAsync("127.0.0.1", new Uri(server.ListeningAddress!).Port);
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
            "POST /api/hosts/test/heartbeat HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{\"name\":\""));
        await Task.Delay(100); // A deliberately incomplete request makes graceful shutdown asynchronous.
        var context = new PausedContext();
        var previous = SynchronizationContext.Current;
        Task stopping;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            stopping = server.DisposeAsync().AsTask();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        connection.Dispose();
        try
        {
            var completed = await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(2))) == stopping;
            Assert.True(completed, $"API disposal is waiting for the blocked caller context; queued continuations: {context.Pending}.");
            await stopping;
        }
        finally
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!stopping.IsCompleted && DateTime.UtcNow < deadline)
            {
                context.Pump();
                await Task.Delay(10);
            }
        }
    }

    private sealed class PausedContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();
        public int Pending => _queue.Count;
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Enqueue((callback, state));
        public void Pump()
        {
            var previous = Current;
            try
            {
                SetSynchronizationContext(this);
                while (_queue.TryDequeue(out var work)) work.Callback(work.State);
            }
            finally { SetSynchronizationContext(previous); }
        }
    }
}
