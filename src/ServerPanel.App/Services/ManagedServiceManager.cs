using System.Collections.Concurrent;
using System.Diagnostics;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class ManagedServiceManager : IDisposable
{
    private static readonly HttpClient HealthClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private const long MaxLogBytes = 5 * 1024 * 1024;
    private const int LogArchiveCount = 3;
    private readonly IPanelStore? _store;
    private readonly LatestOutput _output;
    public event EventHandler? OutputChanged;
    public IReadOnlyList<OutputLine> GetOutput(string serviceId, int limit = LatestOutput.Capacity) =>
        _output.Get("service", serviceId, limit);
    private readonly string? _logsRoot;
    private readonly ConcurrentDictionary<string, Process> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _inputGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Process, byte> _failedInput = new();
    private readonly ConcurrentDictionary<Process, byte> _stdinProcesses = new();

    public async Task SendInputAsync(string id, int expectedPid, DateTimeOffset expectedStartedUtc, string text)
    {
        text = ConsoleInput.Validate(text);
        var gate = _inputGates.GetOrAdd(id, _ => new SemaphoreSlim(1));
        if (!await gate.WaitAsync(0).ConfigureAwait(false)) throw new InvalidOperationException("Another console write is in progress.");
        Process? process = null;
        var writing = false;
        try
        {
            lock (GetServiceGate(id))
            {
                if (_disposed || !_processes.TryGetValue(id, out process) || process.HasExited ||
                    process.Id != expectedPid || process.StartTime.ToUniversalTime() != expectedStartedUtc.UtcDateTime ||
                    !_stdinProcesses.ContainsKey(process) || _failedInput.ContainsKey(process))
                    throw new InvalidOperationException("Input is unavailable or the process identity changed. Restart through the panel to attach stdin.");
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            writing = true;
            var writer = process.StandardInput;
            var write = Task.Run(async () =>
            {
                await writer.WriteLineAsync(text.AsMemory(), timeout.Token).ConfigureAwait(false);
                await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
            });
            // Some synchronous anonymous-pipe implementations cannot abort an in-flight OS write.
            // Bound the caller's wait as well; a timed-out pipe stays disabled, never retried.
            await write.WaitAsync(timeout.Token).ConfigureAwait(false);
            RecordEvent(id, "Console", "Console input written to stdin (not an execution acknowledgement)");
        }
        catch (Exception) when (writing && process is not null)
        {
            // A cancelled/failed write may have partially arrived. Never resend it automatically.
            _failedInput.TryAdd(process, 0);
            throw;
        }
        finally { gate.Release(); NotifyChanged(); }
    }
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

    public string GetLogDirectory(string serviceId)
    {
        _ = FindProfile(serviceId);
        var directory = Path.Combine(_logsRoot ?? throw new InvalidOperationException("Log storage is unavailable."), serviceId);
        Directory.CreateDirectory(directory);
        return directory;
    }

    public void OpenLogDirectory(string serviceId)
    {
        var directory = GetLogDirectory(serviceId);
        Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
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

    public ManagedServiceProfile AddExecutable(string executablePath)
    {
        var path = Path.GetFullPath(executablePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Selected executable does not exist.", path);
        var name = Path.GetFileNameWithoutExtension(path);
        var profile = new ManagedServiceProfile(Guid.NewGuid().ToString("N"), name, path, string.Empty,
            Path.GetDirectoryName(path)!, DateTimeOffset.UtcNow);
        RequireStore().SaveManagedService(profile);
        RecordEvent(profile.Id, "Profile", "Local service profile added");
        NotifyChanged();
        return profile;
    }

    public void StartLoginServices()
    {
        foreach (var profile in _store?.LoadManagedServices() ?? [])
        {
            if (!profile.StartAtLogin || _disposed) continue;
            try
            {
                Start(profile.Id); // StartCore reattaches only to a verified PID/path/start time.
                RecordEvent(profile.Id, "Login", "Windows login startup processed");
            }
            catch (Exception exception)
            {
                RecordEvent(profile.Id, "Error", $"Windows login startup failed: {exception.GetType().Name}");
                AttentionRequired?.Invoke(this, $"{profile.Name}: Windows login startup failed ({exception.GetType().Name})");
            }
        }
    }

    public void Start(string id)
    {
        lock (GetServiceGate(id))
        {
            CancelRecovery(id);
            _restartAttempts.TryRemove(id, out _);
            StartCore(id);
        }
    }

    public static string ControlRuntimeId(ManagedServiceSnapshot snapshot) => snapshot.IsRunning
        ? $"pid:{snapshot.ProcessId}:{snapshot.Profile.ProcessStartedUtc?.UtcTicks}"
        : "stopped";

    public void ExecuteRemoteControl(ServerPanel.Connection.ControlRequest request) => ExecuteRemoteControl(request, null);
    public void ExecuteRemoteControl(ServerPanel.Connection.ControlRequest request, Func<bool>? authorize)
    {
        lock (GetServiceGate(request.ServiceId))
        {
            if (_disposed || request.ExpiresAtUtc <= DateTimeOffset.UtcNow || authorize?.Invoke() == false) throw new ControlTargetChangedException();
            var snapshot = GetServiceSnapshot(FindProfile(request.ServiceId));
            if (ControlRuntimeId(snapshot) != request.ExpectedRuntimeId) throw new ControlTargetChangedException();
            switch (request.Action)
            {
                case "start": Start(request.ServiceId); break;
                case "stop": Stop(request.ServiceId); break;
                case "restart": Restart(request.ServiceId); break;
                default: throw new ControlTargetChangedException();
            }
        }
    }

    private void StartCore(string id)
    {
        var profile = FindProfile(id);
        if (!_processes.TryGetValue(id, out var current) && profile.ProcessId is not null)
            current = TryAttach(profile);
        if (current is not null)
        {
            if (!current.HasExited) return;
            _processes.TryRemove(id, out _);
            current.Dispose();
        }

        if (!File.Exists(profile.ExecutablePath))
            throw new FileNotFoundException("Managed executable was not found.", profile.ExecutablePath);
        if (!Directory.Exists(profile.WorkingDirectory))
            throw new DirectoryNotFoundException($"Working directory was not found: {profile.WorkingDirectory}");

        IReadOnlyDictionary<string, string> environment;
        try { environment = ServiceEnvironment.Resolve(profile.EnvironmentVariables); }
        catch (Exception exception)
        {
            RecordEvent(id, "Error", $"Environment configuration rejected: {exception.GetType().Name}");
            throw;
        }
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = profile.ExecutablePath,
                Arguments = profile.Arguments,
                WorkingDirectory = profile.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = profile.ConsoleInputEnabled,
            },
            EnableRaisingEvents = true,
        };
        foreach (var variable in environment)
            process.StartInfo.Environment[variable.Key] = variable.Value;
        process.Exited += (_, _) => QueueProcessExit(id, process);
        var logDirectory = GetLogDirectory(id);
        var standardOutputPath = Path.Combine(logDirectory, "stdout.log");
        var standardErrorPath = Path.Combine(logDirectory, "stderr.log");
        process.OutputDataReceived += (_, eventArgs) => CaptureOutput(id, "stdout", standardOutputPath, eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => CaptureOutput(id, "stderr", standardErrorPath, eventArgs.Data);
        AppendLogLine(standardOutputPath, $"--- {DateTimeOffset.Now:O} starting {profile.Name} ---");
        AppendLogLine(standardErrorPath, $"--- {DateTimeOffset.Now:O} starting {profile.Name} ---");
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Could not start '{profile.Name}'.");
            if (profile.ConsoleInputEnabled) _stdinProcesses.TryAdd(process, 0);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch (Exception exception)
        {
            process.Dispose();
            RecordEvent(id, "Error", $"Start failed: {exception.GetType().Name}");
            throw;
        }

        var runningProfile = profile with
        {
            ProcessId = process.Id,
            ProcessStartedUtc = process.StartTime.ToUniversalTime(),
        };
        try
        {
            RequireStore().SaveManagedService(runningProfile);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); }
            finally { process.Dispose(); }
            throw;
        }

        if (!_processes.TryAdd(id, process))
        {
            try
            {
                process.Kill(entireProcessTree: true);
                RequireStore().SaveManagedService(profile with { ProcessId = null, ProcessStartedUtc = null });
            }
            finally { process.Dispose(); }
            throw new InvalidOperationException($"'{profile.Name}' is already being started.");
        }
        _lastExit.TryRemove(id, out _);
        _healthStates.TryRemove(id, out _);
        _healthProbeTimes.TryRemove(id, out _);
        _lastNotifiedHealth.TryRemove(id, out _);
        RecordEvent(id, "Started", $"Process started with PID {process.Id}");
        if (process.HasExited) OnProcessExited(id, process);
        NotifyChanged();
    }

    public void Stop(string id)
    {
        lock (GetServiceGate(id))
        {
            CancelRecovery(id);
            StopCore(id);
        }
    }

    public bool ForceStop(ForceStopTarget target)
    {
        lock (GetServiceGate(target.ServiceId))
        {
            var profile = FindProfile(target.ServiceId);
            if (!_processes.TryGetValue(target.ServiceId, out var process) || process.HasExited ||
                process.Id != target.ProcessId || profile.ProcessStartedUtc != target.StartedUtc)
                return false;
            CancelRecovery(target.ServiceId);
            RecordEvent(target.ServiceId, "ForceStop", "Explicit force stop after 5-second hold");
            StopCore(target.ServiceId, forceStop: true);
            return true;
        }
    }

    private void StopCore(string id, bool forceStop = false)
    {
        if (!_processes.TryGetValue(id, out var process)) return;
        var profile = FindProfile(id);
        _intentionalStops[id] = 0;
        _restartAttempts.TryRemove(id, out _);
        try
        {
            if (!process.HasExited)
            {
                var graceful = !forceStop && !profile.ForceStop && process.CloseMainWindow();
                if (!graceful || !process.WaitForExit(Math.Clamp(profile.StopTimeoutSeconds, 1, 120) * 1000))
                {
                    RecordEvent(id, "Stopping", graceful
                        ? "Graceful stop timed out; terminating the process tree"
                        : forceStop || profile.ForceStop ? "Terminating the process tree" : "No main window; terminating the process tree");
                    process.Kill(entireProcessTree: true);
                }
                if (!process.WaitForExit(5000))
                    throw new TimeoutException("Managed process did not stop within 5 seconds.");
            }
            _lastExit[id] = "Stopped by ServerPanel";
            RecordEvent(id, "Stopped", "Process stopped by ServerPanel");
            ClearPersistedProcess(id);
        }
        catch (Exception exception)
        {
            RecordEvent(id, "StopFailed", $"Process stop failed: {exception.Message}");
            throw;
        }
        finally
        {
            // A failed stop must not lose ownership of a still-running process.
            if (process.HasExited)
            {
                if (_processes.TryRemove(id, out var removed)) removed.Dispose();
                _intentionalStops.TryRemove(id, out _);
            }
            NotifyChanged();
        }
    }

    public void Restart(string id)
    {
        lock (GetServiceGate(id))
        {
            CancelRecovery(id);
            // Do not stop a running service for a restart that cannot resolve its configuration.
            ServiceEnvironment.Resolve(FindProfile(id).EnvironmentVariables);
            if (_processes.ContainsKey(id)) StopCore(id);
            _restartAttempts.TryRemove(id, out _);
            StartCore(id);
        }
    }

    public void UpdateLaunchSettings(string id, string arguments, string workingDirectory, string category,
        bool autoRestart, int maxRestartAttempts, string healthCheckUrl,
        bool forceStop = false, int stopTimeoutSeconds = 3,
        IReadOnlyList<ServiceEnvironmentVariable>? environmentVariables = null, bool? startAtLogin = null, bool? consoleInputEnabled = null)
    {
        lock (GetServiceGate(id))
        {
            var profile = FindProfile(id);
            if (!_processes.TryGetValue(id, out var process) && profile.ProcessId is not null)
                process = TryAttach(profile);
            if (process is not null && !process.HasExited)
                throw new InvalidOperationException("Stop the managed process before editing its launch settings.");
            var normalizedWorkingDirectory = Path.GetFullPath(workingDirectory);
            if (!Directory.Exists(normalizedWorkingDirectory))
                throw new DirectoryNotFoundException($"Working directory was not found: {normalizedWorkingDirectory}");
            RequireStore().SaveManagedService(profile with
            {
                Arguments = arguments.Trim(),
                WorkingDirectory = normalizedWorkingDirectory,
                Category = NormalizeCategory(category),
                AutoRestart = autoRestart,
                MaxRestartAttempts = Math.Clamp(maxRestartAttempts, 1, 20),
                HealthCheckUrl = NormalizeHealthCheckUrl(healthCheckUrl),
                ForceStop = forceStop,
                StopTimeoutSeconds = Math.Clamp(stopTimeoutSeconds, 1, 120),
                EnvironmentVariables = ServiceEnvironment.Normalize(environmentVariables ?? profile.EnvironmentVariables),
                StartAtLogin = startAtLogin ?? profile.StartAtLogin,
                ConsoleInputEnabled = consoleInputEnabled ?? profile.ConsoleInputEnabled,
            });
            CancelRecovery(id);
            RecordEvent(id, "Settings", "Launch settings updated");
            NotifyChanged();
        }
    }

    public void Remove(string id)
    {
        lock (GetServiceGate(id))
            RemoveCore(id);
    }

    private void RemoveCore(string id)
    {
        CancelRecovery(id);
        var profile = FindProfile(id);
        if (!_processes.ContainsKey(id) && profile.ProcessId is not null)
            TryAttach(profile);
        if (_processes.TryGetValue(id, out var process) && !process.HasExited)
            throw new InvalidOperationException("Stop the managed process before removing it.");
        if (_processes.TryRemove(id, out var stoppedProcess))
            stoppedProcess.Dispose();
        _lastExit.TryRemove(id, out _);
        RequireStore().DeleteManagedService(id);
        NotifyChanged();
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

    private void OnProcessExited(string id, Process process)
    {
        _failedInput.TryRemove(process, out _);
        _stdinProcesses.TryRemove(process, out _);
        lock (GetServiceGate(id))
        {
            if (_disposed) return;
            if (_processes.TryGetValue(id, out var current) && ReferenceEquals(current, process) &&
                _handledExits.TryAdd(process, 0))
            {
                string result;
                try { result = $"Exited with code {process.ExitCode}"; }
                catch (InvalidOperationException) { result = "Process exited"; }
                _lastExit[id] = result;
                RecordEvent(id, "Exited", result);
                ClearPersistedProcess(id);
                NotifyChanged();
                if (!_intentionalStops.TryRemove(id, out _))
                {
                    var profile = _store?.LoadManagedServices().FirstOrDefault(item => item.Id == id);
                    AttentionRequired?.Invoke(this, $"{profile?.Name ?? id}: {result}");
                    ScheduleRestart(id);
                }
            }
        }
    }

    private void QueueProcessExit(string id, Process process) =>
        _ = Task.Run(() => OnProcessExited(id, process));

    private void ScheduleRestart(string id)
    {
        if (_disposed) return;
        ManagedServiceProfile profile;
        try { profile = FindProfile(id); }
        catch (KeyNotFoundException) { return; }
        if (!profile.AutoRestart) return;

        var attempt = _restartAttempts.AddOrUpdate(id, 1, static (_, current) => current + 1);
        if (attempt > profile.MaxRestartAttempts)
        {
            RecordEvent(id, "Recovery", $"Automatic restart stopped after {profile.MaxRestartAttempts} attempts");
            NotifyChanged();
            return;
        }

        var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, attempt)));
        var generation = _recoveryGenerations.GetOrAdd(id, 0);
        RecordEvent(id, "Recovery", $"Automatic restart {attempt}/{profile.MaxRestartAttempts} in {delay.TotalSeconds:N0}s");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _lifetimeToken);
                lock (GetServiceGate(id))
                {
                    if (_disposed || _recoveryGenerations.GetOrAdd(id, 0) != generation || !FindProfile(id).AutoRestart) return;
                    StartCore(id);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                RecordEvent(id, "Error", $"Automatic restart failed: {exception.GetType().Name}");
                lock (GetServiceGate(id))
                    if (_recoveryGenerations.GetOrAdd(id, 0) == generation) ScheduleRestart(id);
                NotifyChanged();
            }
        });
    }

    private void QueueHealthProbe(ManagedServiceProfile profile, Process process)
    {
        if (string.IsNullOrWhiteSpace(profile.HealthCheckUrl)) return;
        var now = DateTimeOffset.UtcNow;
        if (_healthProbeTimes.TryGetValue(profile.Id, out var last) && now - last < TimeSpan.FromSeconds(10)) return;
        _healthProbeTimes[profile.Id] = now;
        _ = Task.Run(async () =>
        {
            string status;
            try
            {
                using var response = await HealthClient.GetAsync(profile.HealthCheckUrl, _lifetimeToken);
                status = response.IsSuccessStatusCode
                    ? "Healthy"
                    : $"Unhealthy · HTTP {(int)response.StatusCode}";
            }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested) { return; }
            catch { status = "Unhealthy · no response"; }
            lock (GetServiceGate(profile.Id))
            {
                if (_disposed || !_processes.TryGetValue(profile.Id, out var current) ||
                    !ReferenceEquals(current, process) || process.HasExited) return;
                _healthStates[profile.Id] = status;
                if (status.StartsWith("Unhealthy", StringComparison.OrdinalIgnoreCase))
                {
                    if (_lastNotifiedHealth.TryAdd(profile.Id, 0))
                    {
                        RecordEvent(profile.Id, "Health", status);
                        AttentionRequired?.Invoke(this, $"{profile.Name}: {status}");
                    }
                }
                else _lastNotifiedHealth.TryRemove(profile.Id, out _);
                NotifyChanged();
            }
        });
    }

    private Process? TryAttach(ManagedServiceProfile profile)
    {
        if (profile.ProcessId is not { } processId || profile.ProcessStartedUtc is not { } expectedStart)
            return null;

        try
        {
            var process = Process.GetProcessById(processId);
            var executable = process.MainModule?.FileName;
            var started = process.StartTime.ToUniversalTime();
            if (string.IsNullOrWhiteSpace(executable) ||
                !string.Equals(Path.GetFullPath(executable), profile.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs((started - expectedStart).TotalSeconds) > 2)
            {
                process.Dispose();
                ClearPersistedProcess(profile.Id);
                _lastExit[profile.Id] = "Previous process is no longer running";
                return null;
            }

            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => QueueProcessExit(profile.Id, process);
            if (!_processes.TryAdd(profile.Id, process))
            {
                process.Dispose();
                return _processes.GetValueOrDefault(profile.Id);
            }
            RecordEvent(profile.Id, "Attached", $"Reattached to running process PID {process.Id}");
            return process;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                           System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            ClearPersistedProcess(profile.Id);
            _lastExit[profile.Id] = "Previous process is no longer running or could not be verified";
            return null;
        }
    }

    private void ClearPersistedProcess(string id)
    {
        try
        {
            var profile = FindProfile(id);
            if (profile.ProcessId is not null)
                RequireStore().SaveManagedService(profile with { ProcessId = null, ProcessStartedUtc = null });
        }
        catch (KeyNotFoundException)
        {
            // The profile was removed after its process exited.
        }
    }

    private object GetServiceGate(string id) => _serviceGates.GetOrAdd(id, static _ => new object());
    private readonly ConcurrentDictionary<string, byte> _lastNotifiedHealth = new(StringComparer.OrdinalIgnoreCase);

    private void CancelRecovery(string id) => _recoveryGenerations.AddOrUpdate(id, 1, static (_, value) => value + 1);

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

    private void RecordEvent(string serviceId, string kind, string message)
    {
        try
        {
            _store?.AddManagedServiceEvent(new ManagedServiceEvent(Guid.NewGuid().ToString("N"), serviceId,
                kind, message, DateTimeOffset.UtcNow));
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"ServerPanel could not persist a managed service event: {exception}");
        }
    }

    private void AppendLogLine(string path, string? line)
    {
        if (line is null) return;
        try
        {
            lock (_logGates.GetOrAdd(path, static _ => new object()))
            {
                RotateLogIfNeeded(path);
                File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {line}{Environment.NewLine}");
            }
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"ServerPanel could not append process output: {exception}");
        }
    }

    private void CaptureOutput(string id, string stream, string path, string? line)
    {
        if (line is null) return;
        AppendLogLine(path, line);
        try
        {
            var bounded = line.Length <= LatestOutput.MaxTextLength ? line : line[..LatestOutput.MaxTextLength];
            _output.Append("service", id, [new OutputLineRequest(bounded.Replace('\0', ' '), stream)]);
            OutputChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception exception) { Trace.WriteLine($"ServerPanel could not store latest output: {exception.GetType().Name}"); }
    }

    private static void RotateLogIfNeeded(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < MaxLogBytes) return;

        var oldest = $"{path}.{LogArchiveCount}";
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var archive = LogArchiveCount - 1; archive >= 1; archive--)
        {
            var source = $"{path}.{archive}";
            if (File.Exists(source)) File.Move(source, $"{path}.{archive + 1}");
        }
        File.Move(path, $"{path}.1");
    }

    private void NotifyChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
