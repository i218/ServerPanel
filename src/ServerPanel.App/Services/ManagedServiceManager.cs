using System.Collections.Concurrent;
using System.Diagnostics;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class ManagedServiceManager : IDisposable
{
    private static readonly HttpClient HealthClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private const int LogArchiveCount = 3;
    private readonly IPanelStore? _store;
    private readonly LatestOutput _output;
    public event EventHandler? OutputChanged;
    private readonly string? _logsRoot;
    private readonly ConcurrentDictionary<string, Process> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _inputGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Process, byte> _failedInput = new();
    private readonly ConcurrentDictionary<Process, byte> _stdinProcesses = new();

    private readonly ConcurrentDictionary<string, string> _lastExit = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _serviceGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _logGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _restartAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _intentionalStops = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _healthStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _healthProbeTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly CancellationToken _lifetimeToken;
    private volatile bool _disposed;
    private int _monitoringStarted;
    private readonly ConcurrentDictionary<string, int> _recoveryGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Process, byte> _handledExits = new();

    public event EventHandler? StateChanged;
    public event EventHandler<string>? AttentionRequired;

    public ManagedServiceManager(IPanelStore? store)
    {
        _store = store;
        _output = new LatestOutput(store);
        _lifetimeToken = _shutdown.Token;
        _logsRoot = store is null ? null : Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "logs");
    }

    public IReadOnlyList<ManagedServiceSnapshot> GetServices()
    {
        if (_store is null) return Array.Empty<ManagedServiceSnapshot>();

        return _store.LoadManagedServices().Select(GetServiceSnapshot)
            .OrderBy(service => service.Profile.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(service => service.Profile.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void StartMonitoring()
    {
        if (_disposed || Interlocked.Exchange(ref _monitoringStarted, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try
            {
                do
                {
                    if (_disposed) return;
                    try
                    {
                        foreach (var profile in _store?.LoadManagedServices() ?? [])
                        {
                            var gate = GetServiceGate(profile.Id);
                            if (!Monitor.TryEnter(gate)) continue; // A long Stop must not pause other health checks.
                            try { if (!_disposed) _ = GetServiceSnapshot(profile); }
                            finally { Monitor.Exit(gate); }
                        }
                    }
                    catch (Exception exception) { Trace.WriteLine($"ServerPanel service monitor: {exception.GetType().Name}"); }
                } while (await timer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { }
        });
    }

    public IReadOnlyList<ManagedServiceEvent> GetEvents(string serviceId, int limit = 30,
        DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null) =>
        _store?.GetManagedServiceEvents(serviceId, limit, fromUtc, toUtc) ?? [];

    public IReadOnlyList<ManagedServiceEvent> GetAllEvents(int limit = 100,
        DateTimeOffset? fromUtc = null, DateTimeOffset? toUtc = null) =>
        _store?.GetManagedServiceEvents(null, limit, fromUtc, toUtc) ?? [];

    public string CreateBackup()
    {
        if (_store is not SqlitePanelStore store) throw new InvalidOperationException("SQLite storage is unavailable.");
        return store.CreateBackup(Path.Combine(Path.GetDirectoryName(store.DatabasePath)!, "backups",
            $"serverpanel-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db"));
    }

    private ManagedServiceSnapshot GetServiceSnapshot(ManagedServiceProfile profile)
    {
        lock (GetServiceGate(profile.Id))
        {
            if (!_processes.TryGetValue(profile.Id, out var process))
            {
                process = TryAttach(profile);
                if (process is null)
                    return new ManagedServiceSnapshot(profile, false, null, "Stopped", _lastExit.GetValueOrDefault(profile.Id));
            }

            try
            {
                if (!process.HasExited)
                {
                    QueueHealthProbe(profile, process);
                    return new ManagedServiceSnapshot(profile, true, process.Id,
                        _healthStates.GetValueOrDefault(profile.Id, "Running"), null,
                        _stdinProcesses.ContainsKey(process) && !_failedInput.ContainsKey(process));
                }

                OnProcessExited(profile.Id, process);
                _processes.TryRemove(profile.Id, out _);
                var result = $"Exited with code {process.ExitCode}";
                _lastExit[profile.Id] = result;
                ClearPersistedProcess(profile.Id);
                process.Dispose();
                return new ManagedServiceSnapshot(profile, false, null, "Stopped", result);
            }
            catch (InvalidOperationException)
            {
                _processes.TryRemove(profile.Id, out _);
                ClearPersistedProcess(profile.Id);
                return new ManagedServiceSnapshot(profile, false, null, "Stopped", "Process state unavailable");
            }
        }
    }

    public void StopMonitoring()
    {
        _disposed = true;
        _shutdown.Cancel();
    }

    public void Dispose()
    {
        StopMonitoring();
        foreach (var process in _processes.Values)
            process.Dispose();
        _processes.Clear();
        _stdinProcesses.Clear();
        _failedInput.Clear();
        _shutdown.Dispose();
    }

    private ManagedServiceProfile FindProfile(string id) =>
        RequireStore().LoadManagedServices().FirstOrDefault(profile =>
            string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"Managed service '{id}' was not found.");

    private IPanelStore RequireStore() => _store ?? throw new InvalidOperationException("Managed services require persistent storage.");

    private object GetServiceGate(string id) => _serviceGates.GetOrAdd(id, static _ => new object());
    private readonly ConcurrentDictionary<string, byte> _lastNotifiedHealth = new(StringComparer.OrdinalIgnoreCase);

    private static string NormalizeCategory(string category) => string.IsNullOrWhiteSpace(category)
        ? "Other"
        : category.Trim().Length <= 64 ? category.Trim() : category.Trim()[..64];

    private static string NormalizeHealthCheckUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("Health check must be an absolute HTTP or HTTPS URL.", nameof(value));
        return uri.AbsoluteUri;
    }

    private void NotifyChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
