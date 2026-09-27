using System.Collections.Concurrent;
using System.Diagnostics;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class ManagedServiceManager : IDisposable
{
    private readonly IPanelStore? _store;
    private readonly ConcurrentDictionary<string, Process> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _lastExit = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, object> _serviceGates = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler? StateChanged;

    public ManagedServiceManager(IPanelStore? store) => _store = store;

    public IReadOnlyList<ManagedServiceSnapshot> GetServices()
    {
        if (_store is null) return Array.Empty<ManagedServiceSnapshot>();

        return _store.LoadManagedServices().Select(GetServiceSnapshot).ToArray();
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
                    return new ManagedServiceSnapshot(profile, true, process.Id, "Running", null);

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
        NotifyChanged();
        return profile;
    }

    public void Start(string id)
    {
        lock (GetServiceGate(id))
            StartCore(id);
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

        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = profile.ExecutablePath,
                Arguments = profile.Arguments,
                WorkingDirectory = profile.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
            EnableRaisingEvents = true,
        };
        process.Exited += (_, _) => OnProcessExited(id, process);
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Could not start '{profile.Name}'.");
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
        if (process.HasExited) OnProcessExited(id, process);
        NotifyChanged();
    }

    public void Stop(string id)
    {
        lock (GetServiceGate(id))
            StopCore(id);
    }

    private void StopCore(string id)
    {
        if (!_processes.TryGetValue(id, out var process)) return;
        try
        {
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(3000))
                    process.Kill(entireProcessTree: true);
                if (!process.WaitForExit(5000))
                    throw new TimeoutException("Managed process did not stop within 5 seconds.");
            }
            _lastExit[id] = "Stopped by ServerPanel";
            ClearPersistedProcess(id);
        }
        finally
        {
            if (_processes.TryRemove(id, out var removed)) removed.Dispose();
            NotifyChanged();
        }
    }

    public void Restart(string id)
    {
        lock (GetServiceGate(id))
        {
            if (_processes.ContainsKey(id)) StopCore(id);
            StartCore(id);
        }
    }

    public void UpdateLaunchSettings(string id, string arguments, string workingDirectory)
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
            });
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

    public void Dispose()
    {
        foreach (var process in _processes.Values)
            process.Dispose();
        _processes.Clear();
    }

    private ManagedServiceProfile FindProfile(string id) =>
        RequireStore().LoadManagedServices().FirstOrDefault(profile =>
            string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"Managed service '{id}' was not found.");

    private IPanelStore RequireStore() => _store ?? throw new InvalidOperationException("Managed services require persistent storage.");

    private void OnProcessExited(string id, Process process)
    {
        if (_processes.TryGetValue(id, out var current) && ReferenceEquals(current, process))
        {
            string result;
            try { result = $"Exited with code {process.ExitCode}"; }
            catch (InvalidOperationException) { result = "Process exited"; }
            _lastExit[id] = result;
            ClearPersistedProcess(id);
            NotifyChanged();
        }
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
            process.Exited += (_, _) => OnProcessExited(profile.Id, process);
            if (!_processes.TryAdd(profile.Id, process))
            {
                process.Dispose();
                return _processes.GetValueOrDefault(profile.Id);
            }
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

    private void NotifyChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}
