using System.Security.Cryptography;
using System.Text.Json;
using ServerPanel.Connection;
using ServerPanel.RemoteControl;
using ServerPanel.Security;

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
    private readonly ControlJournal? _commands = !options.ControlEnabled ? null : new(options.ControlDatabase!, options.InstanceId);
    private AccountMailbox? _accounts;
    public SessionDirectory? AccountDirectory()
    {
        var snapshot = Read()?.Snapshot;
        if (options.AccountIssuerPublicKey is null || snapshot?.SessionDirectory is null) return null;
        var directory = AccountCrypto.Read<SessionDirectory>(snapshot.SessionDirectory, options.AccountIssuerPublicKey, "ServerPanel/directory/v1");
        return directory is not null && directory.InstanceId == options.InstanceId && directory.ActiveSessions is { Length: <= 512 } &&
            directory.AuthorizedKeyHashes is { Length: <= 256 } && directory.CreatedAtUtc > DateTimeOffset.UtcNow.AddSeconds(-30) &&
            directory.CreatedAtUtc < DateTimeOffset.UtcNow.AddSeconds(60) ? directory : null;
    }
    public AccountSession? AccountSession(string token)
    {
        if (options.AccountIssuerPublicKey is null) return null;
        var claims = AccountCrypto.ReadSession(token, options.AccountIssuerPublicKey, options.InstanceId);
        return claims is not null && AccountDirectory()?.ActiveSessions.Contains(claims.SessionId) == true ? claims : null;
    }
    public AccountMailbox Accounts
    {
        get { lock (_gate) return _accounts ??= new(options.InstanceId, options.AccountIssuerPublicKey ?? throw new AccountOfflineException(), AccountDirectory); }
    }
    public RelayAccountReply ExchangeAccounts(RelayAccountExchange exchange)
    {
        lock (_gate)
        {
            if (exchange is null || exchange.InstanceId != options.InstanceId || exchange.SessionId != _session ||
                _clock.GetUtcNow() - _sessionSeen >= options.Freshness) throw new RelayOfflineException();
        }
        return Accounts.Exchange(exchange.Results);
    }

    public ControlResult QueueControl(ControlRequest request)
    {
        if (_commands is null) throw new RelayOfflineException();
        if (!ControlProtocol.Valid(request)) throw new ArgumentException("Invalid control request.");
        if (options.AccountIssuerPublicKey is not null && (request.Proof is not { } proof ||
            AccountSession(proof.SessionToken) is not { Role: "owner" or "operator" } actor || !AccountCrypto.VerifyCommand(request, actor)))
            throw new UnauthorizedAccessException();
        if (_commands.Get(request.RequestId) is not null) return _commands.Accept(request, "relay", _clock.GetUtcNow());
        var live = Read() ?? throw new RelayOfflineException();
        if (live.Info.ControlSessionId != request.PanelSessionId || request.InstanceId != options.InstanceId ||
            !live.Info.Capabilities.Contains("service-control") ||
            !(request.TargetKind == "service"
                ? live.Snapshot.Services.Any(service => service.Id == request.ServiceId && service.RuntimeId == request.ExpectedRuntimeId)
                : live.Snapshot.Hosts.Any(host => host.Id == request.ServiceId && host.RuntimeId == request.ExpectedRuntimeId && (!ControlProtocol.IsBranchAction(request.Action) || host.SupportsBranchControl))))
            throw new ControlConflictException();
        return _commands.Accept(request, "relay", _clock.GetUtcNow());
    }
    public ControlResult? GetControl(Guid id) => _commands?.Get(id);
    public RelayControlReply Exchange(RelayControlExchange exchange)
    {
        lock (_gate)
        {
            if (exchange is null || exchange.InstanceId != options.InstanceId || exchange.SessionId != _session ||
                _clock.GetUtcNow() - _sessionSeen >= options.Freshness) throw new RelayOfflineException();
            if (exchange.Results is null || exchange.Results.Length > 128 || exchange.Results.Any(result => result is null || !ControlProtocol.Valid(result.Request)))
                throw new ArgumentException("Invalid result batch.");
            if (_commands is null) return new([]);
            foreach (var result in exchange.Results)
            {
                if (options.AccountIssuerPublicKey is not null && (result.Confirmation is null ||
                    AccountCrypto.Read<ControlResult>(result.Confirmation, options.AccountIssuerPublicKey, "ServerPanel/control-reply/v1") != (result with { Confirmation = null })))
                    throw new UnauthorizedAccessException();
                _commands.ApplyAgentResult(result, _clock.GetUtcNow());
            }
            var commands = _commands.Pending();
            foreach (var result in commands)
                _commands.Transition(result.Request.RequestId, "Queued", "Dispatched", "sent-to-panel", _clock.GetUtcNow());
            return new(commands.Select(result => result.Request).ToArray());
        }
    }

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
        if (options.AccountIssuerPublicKey is null && (update.Snapshot.SessionDirectory is not null || update.Snapshot.Signature is not null))
            return RelayAcceptance.Invalid; // Never publish an account-mode snapshot through legacy shared keys.
        if (options.AccountIssuerPublicKey is not null && !AccountCrypto.VerifySnapshot(update.Snapshot, options.AccountIssuerPublicKey)) return RelayAcceptance.Invalid;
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
            (info.Capabilities is ["snapshot"] || info.Capabilities is ["snapshot", "service-control"] && info.ControlSessionId is { } session && session != Guid.Empty) &&
            update.Snapshot is { } snapshot && snapshot.InstanceId == options.InstanceId && snapshot.ControlSessionId == info.ControlSessionId &&
            snapshot.CapturedAtUtc != default && snapshot.Hosts is { Length: <= 5000 } && snapshot.Services is { Length: <= 5000 } &&
            snapshot.Hosts.All(host => host is not null && Text(host.Id, 128) && Text(host.Name, 256) && Text(host.Category, 64) &&
                (host.ParentId is null || Text(host.ParentId, 128)) &&
                Text(host.Health, 128) && host.LastSeenUtc != default && Metric(host.CpuPercent, 100) && Metric(host.MemoryMb) &&
                Metric(host.RequestsPerMinute) && Metric(host.ErrorRatePercent, 100) && host.UptimeSeconds >= 0) &&
            snapshot.Services.All(service => service is not null && Text(service.Id, 128) && Text(service.Name, 256) && Text(service.Category, 64)) &&
            HostRelationships.IsAcyclic(snapshot.Hosts.Select(host => new HostReference(host.Id, host.ParentId)));
    }
}
public sealed class RelayOfflineException : Exception;
