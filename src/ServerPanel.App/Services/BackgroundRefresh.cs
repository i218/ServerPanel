namespace ServerPanel.App.Services;

/// <summary>One background read at a time; bursts collapse into one follow-up read.</summary>
public sealed class BackgroundRefresh<T>(Func<CancellationToken, Task<T>> load,
    Func<Action, Task> dispatch, Action<T> apply, Action<Exception> onError,
    TimeSpan? minimumInterval = null) : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private bool _requested;
    private bool _running;
    private bool _enabled = true;
    private bool _disposed;
    private readonly TimeSpan _interval = minimumInterval ?? TimeSpan.FromMilliseconds(250);

    public void SetEnabled(bool enabled)
    {
        lock (_gate) { _enabled = enabled; if (!enabled) _requested = false; }
        if (enabled) Request();
    }

    public void Request()
    {
        lock (_gate)
        {
            if (_disposed || !_enabled) return;
            _requested = true;
            if (_running) return;
            _running = true;
        }
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_disposed || !_enabled || !_requested) return;
                    _requested = false;
                }
                await Task.Delay(_interval, _shutdown.Token).ConfigureAwait(false);
                lock (_gate) if (_disposed || !_enabled) return;
                var value = await load(_shutdown.Token).ConfigureAwait(false);
                await dispatch(() =>
                {
                    lock (_gate) if (!_disposed && _enabled) apply(value);
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception exception)
        {
            try { await dispatch(() => { lock (_gate) if (!_disposed && _enabled) onError(exception); }).ConfigureAwait(false); }
            catch { /* Shutdown must not leave an unobserved background exception. */ }
        }
        finally
        {
            lock (_gate)
            {
                _running = false;
                // Preserve a request arriving while a failed read was unwinding.
                if (!_disposed && _enabled && _requested) Request();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; _requested = false; }
        _shutdown.Cancel();
    }
}
