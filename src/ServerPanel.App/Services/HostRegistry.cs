using System.Collections.Concurrent;
using ServerPanel.App.Models;

namespace ServerPanel.App.Services;

public sealed class HostRegistry
{
    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase) { "start", "stop", "restart", "console", "start-tree", "stop-tree", "restart-tree" };
    private readonly ConcurrentDictionary<string, HostSnapshot> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HostCommand> _commandHistory = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _commandHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly IPanelStore? _store;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<(string Host, string Id), HostMessage> _messages = new();
    private readonly object _commandGate = new();
    private readonly LatestOutput _output;
    public event EventHandler? OutputChanged;

    public void RecordOutput(string hostId, OutputBatchRequest request)
    {
        lock (_commandGate)
        {
            var host = GetHost(hostId) ?? throw new KeyNotFoundException("Host is not registered.");
            if (host.SessionId != NormalizeSession(request.SessionId))
                throw new InvalidOperationException("Current sessionId is required for this host.");
            _output.Append("host", host.Id, request.Lines);
        }
        OutputChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<OutputLine> GetOutput(string hostId, int limit = LatestOutput.Capacity) =>
        _output.Get("host", hostId, limit);
    public static readonly TimeSpan CommandLifetime = TimeSpan.FromSeconds(60);

    public event EventHandler<HostHeartbeatEventArgs>? HeartbeatRecorded;
    public event EventHandler? MessagesChanged;

    public HostMessage RecordMessage(string hostId, HostMessageRequest request)
    {
        var host = GetHost(hostId) ?? throw new KeyNotFoundException("Host is not registered.");
        if (string.IsNullOrWhiteSpace(request.Message) || request.Message.Length > 2000 || request.Message.Contains('\0'))
            throw new ArgumentException("Message must contain 1–2000 characters and no NUL characters.");
        if (request.Id is not null && !Guid.TryParseExact(request.Id, "N", out _))
            throw new ArgumentException("Optional message id must be a GUID in N format (32 hexadecimal characters).");
        var message = new HostMessage(request.Id?.ToLowerInvariant() ?? Guid.NewGuid().ToString("N"),
            host.Id, request.Message.Trim(), _timeProvider.GetUtcNow());
        var saved = SaveMessage(message);
        MessagesChanged?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    private HostMessage SaveMessage(HostMessage message)
    {
        if (_store is not null) return _store.SaveHostMessage(message);
        var saved = _messages.GetOrAdd((message.HostId.ToUpperInvariant(), message.Id), message);
        if (saved.Message != message.Message || saved.CommandId != message.CommandId)
            throw new InvalidOperationException("Message id already exists with different content.");
        return saved;
    }

    public IReadOnlyList<HostMessage> GetMessages(string? hostId = null, int limit = 100) =>
        _store?.GetHostMessages(hostId, Math.Clamp(limit, 1, 500)) ?? _messages.Values
            .Where(message => hostId is null || string.Equals(message.HostId, hostId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(message => message.CreatedAtUtc).ThenBy(message => message.Id)
            .Take(Math.Clamp(limit, 1, 500)).ToArray();

    public HostRegistry(IPanelStore? store = null, TimeProvider? timeProvider = null)
    {
        _store = store;
        _output = new LatestOutput(store);
        _timeProvider = timeProvider ?? TimeProvider.System;
        if (_store is null)
            return;

        foreach (var host in _store.LoadHosts())
            _hosts[host.Id] = host;
    }

    public bool IsPersistent => _store is not null;
    public string StorageDescription => _store is null ? "In-memory" : $"SQLite · {_store.RetentionDays} day history";

    public HostSnapshot RecordHeartbeat(string id, HeartbeatRequest heartbeat)
    {
        lock (_commandGate) return RecordHeartbeatCore(id, heartbeat);
    }

    private HostSnapshot RecordHeartbeatCore(string id, HeartbeatRequest heartbeat)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Host id is required.", nameof(id));
        if (string.IsNullOrWhiteSpace(heartbeat.Name)) throw new ArgumentException("Host name is required.", nameof(heartbeat));
        var sessionId = NormalizeSession(heartbeat.SessionId);
        var parent = string.IsNullOrWhiteSpace(heartbeat.ParentId) ? null : heartbeat.ParentId.Trim();
        if (parent is not null && (parent.Length > 128 || parent.Any(char.IsControl))) throw new ArgumentException("parentId must contain 1–128 printable characters.");
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id.Trim() };
        for (var ancestor = parent; ancestor is not null; ancestor = GetHost(ancestor)?.ParentId)
            if (!visited.Add(ancestor)) throw new ArgumentException("A host cannot be its own ancestor.");
        if (heartbeat.SupportsBranchControl && sessionId is null) throw new ArgumentException("Branch control requires sessionId.");
        if (GetHost(id.Trim())?.SessionId is not null && sessionId is null)
            throw new ArgumentException("A session-aware host must keep supplying sessionId.");

        var snapshot = new HostSnapshot(id.Trim(), heartbeat.Name.Trim(),
            Normalized(heartbeat.Environment, "Production"), Normalized(heartbeat.Address, "—"),
            Clamped(heartbeat.CpuPercent, 0, 100), Math.Max(0, heartbeat.MemoryMb),
            Math.Max(0, heartbeat.RequestsPerMinute), Clamped(heartbeat.ErrorRatePercent, 0, 100),
            Math.Max(0, heartbeat.UptimeSeconds), Normalized(heartbeat.Version, "unknown"),
            Normalized(heartbeat.Health, "Healthy"), _timeProvider.GetUtcNow(), NormalizedCategory(heartbeat.Category), sessionId, heartbeat.SupportsConsoleInput, parent, heartbeat.SupportsBranchControl);
        _store?.SaveHeartbeat(snapshot);
        _hosts[id.Trim()] = snapshot;
        RefreshMemoryCommandSafety();
        HeartbeatRecorded?.Invoke(this, new HostHeartbeatEventArgs(snapshot));
        return snapshot;
    }

    public IReadOnlyList<HostSnapshot> GetHosts() => _hosts.Values
        .OrderBy(x => x.Category, StringComparer.OrdinalIgnoreCase)
        .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    public HostSnapshot? GetHost(string id) => _hosts.TryGetValue(id, out var host) ? host : null;
    public Func<string, HostCommand, bool>? RemoteControlDelivery { get; set; }
    public static bool IsBranchAction(string action) => action is "start-tree" or "stop-tree" or "restart-tree";
    private void ValidateBranch(HostSnapshot host)
    {
        if (!host.SupportsBranchControl || host.SessionId is null || _timeProvider.GetUtcNow() - host.LastSeenUtc > TimeSpan.FromSeconds(30))
            throw new InvalidOperationException("A fresh parent controller with supportsBranchControl=true and sessionId is required.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { host.Id };
        for (var id = host.ParentId; id is not null;)
        {
            if (!seen.Add(id) || GetHost(id) is not { } parent || _timeProvider.GetUtcNow() - parent.LastSeenUtc > TimeSpan.FromSeconds(45))
                throw new InvalidOperationException("The controller's parent link is unavailable.");
            id = parent.ParentId;
        }
    }
    public bool CanManageBranch(string hostId)
    {
        if (GetHost(hostId) is not { } host) return false;
        try { ValidateBranch(host); return true; } catch (InvalidOperationException) { return false; }
    }
    public void EnqueueRemoteControl(ServerPanel.Connection.ControlRequest request)
    {
        lock (_commandGate)
        {
            var host = GetHost(request.ServiceId);
            if (host is not null && IsBranchAction(request.Action))
                try { ValidateBranch(host); } catch (InvalidOperationException) { throw new ControlTargetChangedException(); }
            if (host?.SessionId is null || "session:" + host.SessionId != request.ExpectedRuntimeId ||
                _timeProvider.GetUtcNow() - host.LastSeenUtc > TimeSpan.FromSeconds(30) || request.ExpiresAtUtc <= _timeProvider.GetUtcNow())
                throw new ControlTargetChangedException();
            var command = new HostCommand("remote-" + request.RequestId.ToString("N"), request.Action, _timeProvider.GetUtcNow(),
                ExpiresAtUtc: request.ExpiresAtUtc, TargetSessionId: host.SessionId);
            if (_store is not null) _store.EnqueueCommand(host.Id, command);
            else { _commandHistory[command.Id] = command; _commandHosts[command.Id] = host.Id; }
        }
    }
    private bool MayDeliver(string hostId, HostCommand command)
    {
        if (IsBranchAction(command.Action))
        {
            if (GetHost(hostId) is not { } host) return false;
            try { ValidateBranch(host); } catch (InvalidOperationException) { return false; }
        }
        return !command.Id.StartsWith("remote-", StringComparison.Ordinal) || RemoteControlDelivery?.Invoke(hostId, command) == true;
    }

    public HostCommand EnqueueCommand(string hostId, string action, string? input = null, string? expectedSessionId = null)
    {
        lock (_commandGate) return EnqueueCommandCore(hostId, action, input, expectedSessionId);
    }

    private HostCommand EnqueueCommandCore(string hostId, string action, string? input, string? expectedSessionId)
    {
        if (!_hosts.ContainsKey(hostId)) throw new KeyNotFoundException($"Host '{hostId}' is not registered.");
        if (!AllowedActions.Contains(action)) throw new ArgumentException("Action must be start, stop, restart, console, start-tree, stop-tree, or restart-tree.", nameof(action));
        var now = _timeProvider.GetUtcNow();
        var normalizedAction = action.ToLowerInvariant();
        if (IsBranchAction(normalizedAction)) ValidateBranch(GetHost(hostId)!);
        if (normalizedAction == "console")
        {
            input = ConsoleInput.Validate(input);
            var host = GetHost(hostId)!;
            if (!host.SupportsConsoleInput || host.SessionId is null || NormalizeSession(expectedSessionId) != host.SessionId || now - host.LastSeenUtc > TimeSpan.FromSeconds(30))
                throw new InvalidOperationException("Console input requires a fresh heartbeat, sessionId and supportsConsoleInput=true.");
        }
        else if (input is not null) throw new ArgumentException("Input is allowed only for console commands.");
        var command = new HostCommand(Guid.NewGuid().ToString("N"), normalizedAction, now,
            ExpiresAtUtc: now + CommandLifetime,
            TargetSessionId: normalizedAction is "stop" or "restart" or "console" || IsBranchAction(normalizedAction) ? GetHost(hostId)!.SessionId : null, Input: input);
        if (_store is not null)
            _store.EnqueueCommand(hostId, command);
        else
        {
            _commandHistory[command.Id] = command;
            _commandHosts[command.Id] = hostId;
        }
        return command;
    }

    public IReadOnlyList<HostCommand> LeaseCommands(string hostId, TimeSpan? leaseDuration = null, string? sessionId = null)
    {
        lock (_commandGate) return LeaseCommandsCore(hostId, leaseDuration, sessionId);
    }

    private IReadOnlyList<HostCommand> LeaseCommandsCore(string hostId, TimeSpan? leaseDuration, string? sessionId)
    {
        sessionId = NormalizeSession(sessionId);
        var duration = leaseDuration ?? TimeSpan.FromSeconds(30);
        if (duration < TimeSpan.FromSeconds(5) || duration > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        if (_store is not null)
            return _store.LeaseCommands(hostId, duration, sessionId).Where(command => MayDeliver(hostId, command)).ToArray();

        RefreshMemoryCommandSafety();
        if (GetHost(hostId)?.SessionId != sessionId)
            throw new InvalidOperationException("Current sessionId is required; send heartbeat before polling.");

        var now = _timeProvider.GetUtcNow();
        var result = new List<HostCommand>();
        foreach (var command in _commandHistory.Values
                     .Where(command => _commandHosts.TryGetValue(command.Id, out var commandHost) &&
                                       string.Equals(commandHost, hostId, StringComparison.OrdinalIgnoreCase))
                     .Where(command => command.Status == "Pending" ||
                                       command.Status == "Leased" && command.LeaseExpiresAtUtc <= now && !command.Id.StartsWith("remote-", StringComparison.Ordinal))
                     .OrderBy(command => command.CreatedAtUtc).Take(100))
        {
            var leased = command with
            {
                Status = "Leased",
                LeaseExpiresAtUtc = now + (leaseDuration ?? TimeSpan.FromSeconds(30)),
                LeaseToken = Guid.NewGuid().ToString("N"),
            };
            if (_commandHistory.TryUpdate(command.Id, leased, command) && MayDeliver(hostId, leased))
                result.Add(leased);
        }
        return result;
    }

    public bool AcknowledgeCommand(string hostId, string commandId, CommandAcknowledgement acknowledgement)
    {
        lock (_commandGate) return AcknowledgeCommandCore(hostId, commandId, acknowledgement);
    }

    private bool AcknowledgeCommandCore(string hostId, string commandId, CommandAcknowledgement acknowledgement)
    {
        acknowledgement = acknowledgement with { SessionId = NormalizeSession(acknowledgement.SessionId) };
        if (_store is not null)
        {
            var acknowledged = _store.AcknowledgeCommand(hostId, commandId, acknowledgement);
            if (acknowledged) MessagesChanged?.Invoke(this, EventArgs.Empty);
            return acknowledged;
        }
        RefreshMemoryCommandSafety();
        if (GetHost(hostId)?.SessionId != acknowledgement.SessionId) return false;
        if (!_commandHosts.TryGetValue(commandId, out var commandHost) ||
            !string.Equals(commandHost, hostId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!_commandHistory.TryGetValue(commandId, out var command) || command.Status != "Leased" ||
            !string.Equals(command.LeaseToken, acknowledgement.LeaseToken, StringComparison.Ordinal) ||
            command.LeaseExpiresAtUtc is not { } leaseExpiry || leaseExpiry <= _timeProvider.GetUtcNow())
            return false;
        var updated = command with
        {
            Status = acknowledgement.Succeeded ? "Acknowledged" : "Failed",
            LeaseExpiresAtUtc = null,
            LeaseToken = null,
            AcknowledgedAtUtc = _timeProvider.GetUtcNow(),
            Succeeded = acknowledgement.Succeeded,
            Result = string.IsNullOrWhiteSpace(acknowledgement.Result)
                ? null
                : acknowledgement.Result.Length <= 2000 ? acknowledgement.Result.Trim() : acknowledgement.Result[..2000],
        };
        if (!_commandHistory.TryUpdate(commandId, updated, command)) return false;
        if (updated.Result is not null)
            SaveMessage(new HostMessage("ack-" + commandId, commandHost, updated.Result,
                updated.AcknowledgedAtUtc!.Value, commandId));
        MessagesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public IReadOnlyList<HostCommand> GetCommandHistory(string hostId, int limit = 100)
    {
        lock (_commandGate)
        {
            RefreshMemoryCommandSafety();
            return _store?.GetCommandHistory(hostId, Math.Clamp(limit, 1, 500)) ?? _commandHistory.Values
            .Where(command => _commandHosts.TryGetValue(command.Id, out var commandHost) &&
                              string.Equals(commandHost, hostId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(command => command.CreatedAtUtc).Take(Math.Clamp(limit, 1, 500)).ToArray();
        }
    }

    private void RefreshMemoryCommandSafety()
    {
        if (_store is not null) return;
        var now = _timeProvider.GetUtcNow();
        foreach (var command in _commandHistory.Values.Where(command => command.Status is "Pending" or "Leased"))
        {
            var staleSession = (command.Action is "stop" or "restart" or "console" || IsBranchAction(command.Action)) &&
                _commandHosts.TryGetValue(command.Id, out var hostId) && GetHost(hostId)?.SessionId != command.TargetSessionId;
            var expired = command.ExpiresAtUtc <= now &&
                (command.Status == "Pending" || command.LeaseExpiresAtUtc <= now);
            if (!staleSession && !expired) continue;
            _commandHistory[command.Id] = command with
            {
                Status = staleSession ? "Cancelled" : "Expired",
                LeaseToken = null,
                LeaseExpiresAtUtc = null,
                AcknowledgedAtUtc = now,
                Succeeded = false,
                Result = staleSession ? "Host session changed" : "Command validity expired",
            };
        }
    }

    public static string? NormalizeSession(string? sessionId)
    {
        if (sessionId is null) return null;
        if (!Guid.TryParseExact(sessionId, "N", out var session))
            throw new ArgumentException("sessionId must be a GUID in N format (32 hexadecimal characters).");
        return session.ToString("N");
    }

    public IReadOnlyList<HostCommand> DequeueCommands(string hostId) => LeaseCommands(hostId);

    public IReadOnlyList<HeartbeatSample> GetHeartbeatHistory(string hostId, int limit = 120) =>
        _store?.GetHeartbeatHistory(hostId, Math.Clamp(limit, 1, 1000)) ?? Array.Empty<HeartbeatSample>();

    public StorageInfo GetStorageInfo()
    {
        lock (_commandGate)
        {
            RefreshMemoryCommandSafety();
            return _store?.GetStorageInfo() ?? new StorageInfo("Memory", string.Empty, 0, 0,
            _commandHistory.Values.Count(command => command.Status == "Pending"));
        }
    }

    public PanelSummary GetSummary(TimeSpan? onlineWindow = null)
    {
        var hosts = GetHosts();
        var threshold = _timeProvider.GetUtcNow() - (onlineWindow ?? TimeSpan.FromSeconds(15));
        var reachable = HostHierarchy.Build(hosts, _timeProvider.GetUtcNow());
        return new PanelSummary(hosts.Count, reachable.Count(node => node.Host.LastSeenUtc >= threshold && node.UnavailableAncestor is null),
            hosts.Sum(x => x.RequestsPerMinute), hosts.Count == 0 ? 0 : hosts.Average(x => x.CpuPercent));
    }

    private static string Normalized(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    private static string NormalizedCategory(string? value)
    {
        var category = Normalized(value, "Other");
        return category.Length <= 64 ? category : category[..64];
    }
    private static double Clamped(double value, double min, double max) => Math.Clamp(double.IsFinite(value) ? value : 0, min, max);
}
