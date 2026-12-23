using System.Collections.Concurrent;
using System.Diagnostics;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed partial class ManagedServiceManager
{
    public IReadOnlyList<OutputLine> GetOutput(string serviceId, int limit = LatestOutput.Capacity) =>
        _output.Get("service", serviceId, limit);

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
}
