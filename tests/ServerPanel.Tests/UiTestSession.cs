using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;

namespace ServerPanel.Tests;

internal static class UiTestSession
{
    // Avalonia 12.0.3 StartNew passes a captured Task.Run result into the session
    // before Task.Run necessarily returns, so Dispose can dereference a null worker.
    // Create the task before starting it, matching the upstream fix:
    // https://github.com/AvaloniaUI/Avalonia/blob/main/src/Headless/Avalonia.Headless/HeadlessUnitTestSession.cs
    // Keep Dispatch, per-test application isolation and Dispose in the framework.
    public static HeadlessUnitTestSession Start()
    {
        var cancellation = new CancellationTokenSource();
        var queue = new BlockingCollection<(Action Action, ExecutionContext? Context)>();
        var worker = new Task(() =>
        {
            try
            {
                foreach (var work in queue.GetConsumingEnumerable(cancellation.Token))
                {
                    if (work.Context is { } context)
                        ExecutionContext.Run(context, state => ((Action)state!).Invoke(), work.Action);
                    else work.Action();
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }, TaskCreationOptions.DenyChildAttach);
        var constructor = typeof(HeadlessUnitTestSession).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(AppBuilder), typeof(CancellationTokenSource), queue.GetType(), typeof(Task), typeof(bool)], null)
            ?? throw new InvalidOperationException("Review the headless startup workaround after changing Avalonia.");
        var session = (HeadlessUnitTestSession)constructor.Invoke(
            [LogConsoleTests.TestBuilder.BuildAvaloniaApp().UseHarfBuzz(), cancellation, queue, worker, true]);
        worker.Start(TaskScheduler.Default);
        return session;
    }
}
