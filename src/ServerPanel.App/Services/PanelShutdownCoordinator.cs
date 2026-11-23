namespace ServerPanel.App.Services;

/// <summary>Quiesces UI, drains resources off-thread, then closes the lifetime on the UI thread.</summary>
public sealed class PanelShutdownCoordinator(Func<Action, Task> dispatch, Action quiesce,
    Func<Task> cleanup, Action finish, Action<Exception> report, TimeSpan? timeout = null)
{
    private readonly object _gate = new();
    private TaskCompletionSource? _completion;

    public Task RequestAsync()
    {
        lock (_gate)
        {
            if (_completion is not null) return _completion.Task;
            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = RunAsync(_completion);
            return _completion.Task;
        }
    }

    private void Report(Exception exception)
    {
        try { report(exception); }
        catch { /* Diagnostics must not prevent the final shutdown callback. */ }
    }

    private async Task RunAsync(TaskCompletionSource completion)
    {
        try
        {
            try { await dispatch(quiesce).ConfigureAwait(false); }
            catch (Exception exception) { Report(exception); }
            var drain = Task.Run(cleanup);
            try { await drain.WaitAsync(timeout ?? TimeSpan.FromSeconds(6)).ConfigureAwait(false); }
            catch (Exception exception)
            {
                Report(exception);
                // Observe a late fault without extending the shutdown deadline.
                _ = drain.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            try { await dispatch(finish).ConfigureAwait(false); }
            catch (Exception exception) { Report(exception); }
            completion.TrySetResult();
        }
    }
}
