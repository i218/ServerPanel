using System.Collections.Concurrent;
using System.Diagnostics;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class ManagedServiceManager
{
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

    private void CancelRecovery(string id) => _recoveryGenerations.AddOrUpdate(id, 1, static (_, value) => value + 1);
}
