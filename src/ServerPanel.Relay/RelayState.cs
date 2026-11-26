using System.Security.Cryptography;
using System.Text.Json;
using ServerPanel.Connection;

namespace ServerPanel.Relay;

public enum RelayAcceptance { Accepted, Invalid, Conflict, RegistrationLost }

public sealed class RelayState(RelayOptions options, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private Guid _session;
    private DateTimeOffset _sessionSeen;
    private DateTimeOffset _snapshotSeen;
    private long _sequence;
    private byte[]? _digest;
    private RelayUpdate? _latest;

    public RelayAcceptance Register(RelaySession session)
    {
        if (session is null || session.InstanceId != options.InstanceId || session.SessionId == Guid.Empty) return RelayAcceptance.Invalid;
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_session != Guid.Empty && _session != session.SessionId && now - _sessionSeen < options.Freshness)
                return RelayAcceptance.Conflict;
            if (_session != session.SessionId)
            {
                _session = session.SessionId;
                _latest = null;
                _digest = null;
                _sequence = 0;
            }
            _sessionSeen = now;
            return RelayAcceptance.Accepted;
        }
    }

    public RelayAcceptance Publish(RelayUpdate update)
    {
        if (update is null || !Valid(update)) return RelayAcceptance.Invalid;
        // Detach from caller-owned mutable arrays and discard any unknown JSON fields.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(update);
        if (bytes.Length > 2 * 1024 * 1024) return RelayAcceptance.Invalid;
        var copy = JsonSerializer.Deserialize<RelayUpdate>(bytes)!;
        var digest = SHA256.HashData(bytes);
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_session == Guid.Empty) return RelayAcceptance.RegistrationLost;
            if (_session != update.SessionId) return RelayAcceptance.Conflict;
            if (now - _sessionSeen >= options.Freshness) return RelayAcceptance.RegistrationLost;
            if (update.Sequence < _sequence) return RelayAcceptance.Conflict;
            if (update.Sequence == _sequence)
                // Exact duplicates are acknowledged but never extend freshness.
                return _digest is not null && CryptographicOperations.FixedTimeEquals(_digest, digest)
                    ? RelayAcceptance.Accepted : RelayAcceptance.Conflict;
            _sequence = update.Sequence;
            _digest = digest;
            _latest = copy;
            _sessionSeen = _snapshotSeen = now;
            return RelayAcceptance.Accepted;
        }
    }

    public RelayAcceptance Disconnect(RelaySession session)
    {
        if (session is null || session.InstanceId != options.InstanceId || session.SessionId == Guid.Empty) return RelayAcceptance.Invalid;
        lock (_gate)
        {
            if (_session != Guid.Empty && _session != session.SessionId) return RelayAcceptance.Conflict;
            _session = Guid.Empty;
            _latest = null;
            _digest = null;
            _sequence = 0;
            return RelayAcceptance.Accepted;
        }
    }

    public RelayUpdate? Read()
    {
        lock (_gate)
        {
            if (_latest is null || _clock.GetUtcNow() - _snapshotSeen >= options.Freshness) return null;
            return JsonSerializer.Deserialize<RelayUpdate>(JsonSerializer.SerializeToUtf8Bytes(_latest));
        }
    }

    private bool Valid(RelayUpdate update)
    {
        static bool Text(string? value, int max) => value is { Length: > 0 } && value.Length <= max && !value.Contains('\0');
        static bool Metric(double value, double max = double.MaxValue) => double.IsFinite(value) && value >= 0 && value <= max;
        return update.InstanceId == options.InstanceId && update.SessionId != Guid.Empty && update.Sequence > 0 &&
            update.Info is { ProtocolVersion: 1 } info && info.InstanceId == options.InstanceId && Text(info.Version, 128) &&
            info.Capabilities is ["snapshot"] && update.Snapshot is { } snapshot && snapshot.InstanceId == options.InstanceId &&
            snapshot.CapturedAtUtc != default && snapshot.Hosts is { Length: <= 5000 } && snapshot.Services is { Length: <= 5000 } &&
            snapshot.Hosts.All(host => host is not null && Text(host.Id, 128) && Text(host.Name, 256) && Text(host.Category, 64) &&
                Text(host.Health, 128) && host.LastSeenUtc != default && Metric(host.CpuPercent, 100) && Metric(host.MemoryMb) &&
                Metric(host.RequestsPerMinute) && Metric(host.ErrorRatePercent, 100) && host.UptimeSeconds >= 0) &&
            snapshot.Services.All(service => service is not null && Text(service.Id, 128) && Text(service.Name, 256) && Text(service.Category, 64));
    }
}
