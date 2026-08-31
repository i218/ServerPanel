using System.Collections.Concurrent;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class HostRegistry
{
    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase) { "start", "stop", "restart" };
    private readonly ConcurrentDictionary<string, HostSnapshot> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<HostCommand>> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _timeProvider;

    public event EventHandler<HostHeartbeatEventArgs>? HeartbeatRecorded;

    public HostRegistry(TimeProvider? timeProvider = null) => _timeProvider = timeProvider ?? TimeProvider.System;

    public HostSnapshot RecordHeartbeat(string id, HeartbeatRequest heartbeat)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Host id is required.", nameof(id));
        if (string.IsNullOrWhiteSpace(heartbeat.Name)) throw new ArgumentException("Host name is required.", nameof(heartbeat));

        var snapshot = new HostSnapshot(id.Trim(), heartbeat.Name.Trim(),
            Normalized(heartbeat.Environment, "Production"), Normalized(heartbeat.Address, "—"),
            Clamped(heartbeat.CpuPercent, 0, 100), Math.Max(0, heartbeat.MemoryMb),
            Math.Max(0, heartbeat.RequestsPerMinute), Clamped(heartbeat.ErrorRatePercent, 0, 100),
            Math.Max(0, heartbeat.UptimeSeconds), Normalized(heartbeat.Version, "unknown"),
            Normalized(heartbeat.Health, "Healthy"), _timeProvider.GetUtcNow());
        _hosts[id.Trim()] = snapshot;
        HeartbeatRecorded?.Invoke(this, new HostHeartbeatEventArgs(snapshot));
        return snapshot;
    }

    public IReadOnlyList<HostSnapshot> GetHosts() => _hosts.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    public HostSnapshot? GetHost(string id) => _hosts.TryGetValue(id, out var host) ? host : null;

    public HostCommand EnqueueCommand(string hostId, string action)
    {
        if (!_hosts.ContainsKey(hostId)) throw new KeyNotFoundException($"Host '{hostId}' is not registered.");
        if (!AllowedActions.Contains(action)) throw new ArgumentException("Action must be start, stop, or restart.", nameof(action));
        var command = new HostCommand(Guid.NewGuid().ToString("N"), action.ToLowerInvariant(), _timeProvider.GetUtcNow());
        _commands.GetOrAdd(hostId, _ => new ConcurrentQueue<HostCommand>()).Enqueue(command);
        return command;
    }

    public IReadOnlyList<HostCommand> DequeueCommands(string hostId)
    {
        if (!_commands.TryGetValue(hostId, out var queue)) return Array.Empty<HostCommand>();
        var result = new List<HostCommand>();
        while (queue.TryDequeue(out var command)) result.Add(command);
        return result;
    }

    public PanelSummary GetSummary(TimeSpan? onlineWindow = null)
    {
        var hosts = GetHosts();
        var threshold = _timeProvider.GetUtcNow() - (onlineWindow ?? TimeSpan.FromSeconds(15));
        return new PanelSummary(hosts.Count, hosts.Count(x => x.LastSeenUtc >= threshold),
            hosts.Sum(x => x.RequestsPerMinute), hosts.Count == 0 ? 0 : hosts.Average(x => x.CpuPercent));
    }

    private static string Normalized(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    private static double Clamped(double value, double min, double max) => Math.Clamp(double.IsFinite(value) ? value : 0, min, max);
}
