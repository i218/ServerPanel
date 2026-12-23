using System.Collections.Concurrent;
using System.Diagnostics;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class ManagedServiceManager
{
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
}
