using System.Reflection;
using System.Threading.Channels;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.App.ViewModels;

namespace ServerPanel.Tests;

public sealed class BackgroundRefreshTests
{
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task BlockedReadDoesNotBlockRequestsAndBurstsHaveOnlyOneFollowup()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var appliedTwice = NewSignal();
        var reads = 0;
        var applies = 0;
        using var refresh = new BackgroundRefresh<int>(async cancellation =>
        {
            var call = Interlocked.Increment(ref reads);
            if (call == 1) { entered.SetResult(); await release.Task.WaitAsync(cancellation); }
            return call;
        }, action => { action(); return Task.CompletedTask; }, _ =>
        {
            if (Interlocked.Increment(ref applies) == 2) appliedTwice.SetResult();
        }, exception => throw exception, TimeSpan.FromMilliseconds(1));
        refresh.Request();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Task.Run(() => { for (var i = 0; i < 10000; i++) refresh.Request(); }).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, Volatile.Read(ref reads));
        }
        finally { release.TrySetResult(); }
        await appliedTwice.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, reads);
        Assert.Equal(2, applies);
    }

    [Fact]
    public async Task HiddenWindowDropsInFlightResultAndResumesOnShow()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var posted = NewSignal();
        var resumed = NewSignal();
        var applies = 0;
        using var refresh = new BackgroundRefresh<int>(async cancellation =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellation);
            return 1;
        }, action => { action(); posted.TrySetResult(); return Task.CompletedTask; }, _ =>
        {
            Interlocked.Increment(ref applies);
            resumed.TrySetResult();
        }, exception => throw exception, TimeSpan.Zero);
        refresh.Request();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        refresh.SetEnabled(false);
        for (var i = 0; i < 1000; i++) refresh.Request();
        release.SetResult();
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref applies));
        refresh.SetEnabled(true);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, Volatile.Read(ref applies));
    }

    [Fact]
    public async Task DisposalDropsAlreadyPostedCallback()
    {
        var callbacks = Channel.CreateUnbounded<Action>();
        var delivered = NewSignal();
        var applied = false;
        using var refresh = new BackgroundRefresh<int>(_ => Task.FromResult(1), action =>
        {
            callbacks.Writer.TryWrite(action);
            return delivered.Task;
        }, _ => applied = true, exception => throw exception, TimeSpan.Zero);
        refresh.Request();
        var callback = await callbacks.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        refresh.Dispose();
        callback();
        delivered.SetResult();
        Assert.False(applied);
    }

    [Fact]
    public async Task FailedReadCanBeRetriedWithoutLosingARequest()
    {
        var failed = NewSignal();
        var recovered = NewSignal();
        var reads = 0;
        using var refresh = new BackgroundRefresh<int>(_ =>
        {
            if (Interlocked.Increment(ref reads) == 1) throw new IOException("Test read blocked");
            return Task.FromResult(42);
        }, action => { action(); return Task.CompletedTask; }, value =>
        {
            Assert.Equal(42, value);
            recovered.SetResult();
        }, _ => failed.SetResult(), TimeSpan.Zero);
        refresh.Request();
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        refresh.Request();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void RuntimeViewModelNeverReadsStoreOnInputThread()
    {
        var store = DispatchProxy.Create<IPanelStore, InputThreadGuardStore>();
        var guard = (InputThreadGuardStore)store;
        var registry = new HostRegistry(store);
        using var manager = new ManagedServiceManager(store);
        guard.GuardedThread = Environment.CurrentManagedThreadId;
        using var model = new MainWindowViewModel(registry, manager);
        model.SelectedHost = new HostItemViewModel(new HostSnapshot("host", "Host", "Test", "", 0, 0, 0, 0, 0,
            "1", "Healthy", DateTimeOffset.UtcNow));
        model.SelectedCategory = "Other";
        model.SelectedEventPeriod = "Last hour";
        model.DetailsTabIndex = 1;
        model.NavigateCommand.Execute("Services");
        model.SelectedManagedService = new ManagedServiceItemViewModel(new ManagedServiceSnapshot(
            new ManagedServiceProfile("service", "Service", "unused.exe", "", "", DateTimeOffset.UtcNow), false, null, "Stopped", null));
        model.OpenSelectedRecordCommand.Execute(null);
        model.SetWindowVisible(false);
        model.SetWindowVisible(true);
        Assert.Equal(0, guard.InputThreadReads);
    }

    [Fact]
    public void ApplyingSnapshotPreservesDraftAndForceStopIdentity()
    {
        using var manager = new ManagedServiceManager(null);
        using var model = new MainWindowViewModel(new HostRegistry(), manager);
        var profile = new ManagedServiceProfile("service", "Service", "unused.exe", "saved", "", DateTimeOffset.UtcNow,
            ProcessId: 123, ProcessStartedUtc: DateTimeOffset.UtcNow);
        var service = new ManagedServiceSnapshot(profile, true, 123, "Running", null);
        model.NavigateCommand.Execute("Services");
        model.SelectedManagedService = new ManagedServiceItemViewModel(service);
        model.ManagedServiceArguments = "unsaved draft";
        var target = model.GetSelectedForceStopTarget();
        var invalidatedOutsideBatch = false;
        model.PropertyChanged += (_, _) =>
        {
            if (!model.IsApplyingSnapshot && model.GetSelectedForceStopTarget() != target) invalidatedOutsideBatch = true;
        };
        model.ManagedServices.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                model.SelectedManagedService = null; // Simulate the ListBox's temporary cleared selection.
        };
        var snapshot = new PanelUiSnapshot(new StorageInfo("Test", "unused", 30, 0, 0), [service], [], [], [], [], [], [], [],
            new PanelUiQuery(null, profile.Id, false, null, null));
        typeof(MainWindowViewModel).GetMethod("ApplySnapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(model, [snapshot]);
        Assert.Equal("unsaved draft", model.ManagedServiceArguments);
        Assert.Equal(target, model.GetSelectedForceStopTarget());
        Assert.False(invalidatedOutsideBatch);
    }

    [Fact]
    public void OutputRefreshReusesOtherDataAndDoesNotQueryStorageCounters()
    {
        var store = DispatchProxy.Create<IPanelStore, InputThreadGuardStore>();
        var guard = (InputThreadGuardStore)store;
        var registry = new HostRegistry(store);
        using var manager = new ManagedServiceManager(store);
        var initial = PanelUiSnapshot.Read(registry, manager, new PanelUiQuery("host", null, false, null, null));
        var reads = guard.StorageCounterReads;
        var output = PanelUiSnapshot.Read(registry, manager,
            new PanelUiQuery("host", null, true, null, null, OutputOnly: true), initial);
        Assert.Equal(reads, guard.StorageCounterReads);
        Assert.Same(initial.Messages, output.Messages);
        Assert.Same(initial.Services, output.Services);
    }

    public class InputThreadGuardStore : DispatchProxy
    {
        public int GuardedThread { get; set; } = -1;
        public int InputThreadReads { get; private set; }
        public int StorageCounterReads { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "get_DatabasePath") return Path.Combine(Path.GetTempPath(), "unused-panel.db");
            if (method.Name == "get_RetentionDays") return 30;
            if (method.Name == "Dispose") return null;
            if (Environment.CurrentManagedThreadId == GuardedThread)
            {
                InputThreadReads++;
                throw new InvalidOperationException("Synchronous store read on input thread");
            }
            if (method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
                return Array.CreateInstance(method.ReturnType.GetGenericArguments()[0], 0);
            if (method.Name == "GetStorageInfo")
            {
                StorageCounterReads++;
                return new StorageInfo("Test", "unused", 30, 0, 0);
            }
            return method.ReturnType == typeof(bool) ? false : null;
        }
    }
}
