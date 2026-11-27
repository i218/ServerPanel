using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ServerPanel.Connection;

namespace ServerPanel.Security;

public sealed record AccountUser(Guid Id, string Name, string Role, string PublicKey, bool Disabled = false);
public sealed record StoredSession(AccountSession Claims, string Device, bool Revoked = false);
public sealed record AccountInvite(string PublicKey, string Name, string Role, DateTimeOffset ExpiresAtUtc, bool Used = false);
public sealed record AccountChallenge(Guid UserId, string NonceHash, DateTimeOffset ExpiresAtUtc, bool Used = false);
public sealed record AccountAudit(long Id, DateTimeOffset AtUtc, Guid? UserId, Guid? SessionId, Guid? RequestId,
    string Event, string Outcome, string Source, string PreviousHash, string Hash, string? TargetId = null);

/// <summary>The panel, not the relay, owns account/session state and the session issuing key.</summary>
public sealed partial class AccountAuthority : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private readonly string _connection;
    private readonly ECDsa _issuer;
    private HashSet<string> _knownKeys = new(StringComparer.Ordinal);
    private DateTimeOffset _nextCleanup;
    private readonly int _sessionMinutes;
    private readonly int _invitationHours;
    public Guid InstanceId { get; }
    public Guid OwnerId { get; }
    public string IssuerPublicKey { get; }
    public AccountAuthority(string path, Guid instanceId, string ownerPublicKey, int sessionMinutes = 15, int invitationHours = 24)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Account authority currently requires Windows DPAPI; relay validation is cross-platform.");
        if (!Path.IsPathFullyQualified(path) || instanceId == Guid.Empty) throw new ArgumentException("Absolute authority path and UUID required.");
        if (sessionMinutes is < 5 or > 120 || invitationHours is < 1 or > 168) throw new ArgumentOutOfRangeException(nameof(sessionMinutes));
        _sessionMinutes = sessionMinutes; _invitationHours = invitationHours;
        using (var owner = AccountCrypto.OpenPublicKey(ownerPublicKey)) ownerPublicKey = AccountCrypto.PublicKey(owner);
        InstanceId = instanceId;
        OwnerId = AccountCrypto.OwnerId(ownerPublicKey);
        SecurityStorage.PreparePrivateDirectory(Path.GetDirectoryName(path)!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using (var version = db.CreateCommand())
        {
            version.CommandText = "PRAGMA user_version";
            if (Convert.ToInt64(version.ExecuteScalar()) > 1) throw new InvalidOperationException("Account database requires a newer panel.");
        }
        using var tx = db.BeginTransaction();
        using var schema = db.CreateCommand();
        schema.Transaction = tx;
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS auth_meta(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS auth_users(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS auth_sessions(id TEXT PRIMARY KEY,json TEXT NOT NULL,expires INTEGER NOT NULL,revoked INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS auth_invites(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS auth_challenges(id TEXT PRIMARY KEY,json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS auth_operations(id TEXT PRIMARY KEY,json TEXT NOT NULL,expires INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS auth_audit(id INTEGER PRIMARY KEY AUTOINCREMENT,json TEXT NOT NULL);
            CREATE TRIGGER IF NOT EXISTS auth_audit_no_update BEFORE UPDATE ON auth_audit BEGIN SELECT RAISE(ABORT,'append only'); END;
            CREATE TRIGGER IF NOT EXISTS auth_audit_no_delete BEFORE DELETE ON auth_audit BEGIN SELECT RAISE(ABORT,'append only'); END;
            PRAGMA user_version=1;
            """;
        schema.ExecuteNonQuery();
        var identity = Load<string>(db, tx, "auth_meta", "identity");
        var expected = instanceId + ":" + AccountCrypto.Hash(ownerPublicKey);
        if (identity is not null && identity != expected) throw new InvalidOperationException("Authority identity/owner pin mismatch.");
        _issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var storedKey = Load<string>(db, tx, "auth_meta", "issuer");
        if (storedKey is null)
        {
            Save(db, tx, "auth_meta", "identity", expected);
            var material = _issuer.ExportPkcs8PrivateKey();
            try { Save(db, tx, "auth_meta", "issuer", Convert.ToBase64String(ProtectedData.Protect(material, null, DataProtectionScope.CurrentUser))); }
            finally { CryptographicOperations.ZeroMemory(material); }
            Save(db, tx, "auth_users", OwnerId.ToString(), new AccountUser(OwnerId, "Owner", "owner", ownerPublicKey));
        }
        else
        {
            var decrypted = ProtectedData.Unprotect(Convert.FromBase64String(storedKey), null, DataProtectionScope.CurrentUser);
            try { _issuer.ImportPkcs8PrivateKey(decrypted, out _); }
            finally { CryptographicOperations.ZeroMemory(decrypted); }
        }
        IssuerPublicKey = AccountCrypto.PublicKey(_issuer);
        _knownKeys = KnownKeys(db, tx);
        tx.Commit();
    }
    private static HashSet<string> KnownKeys(SqliteConnection db, SqliteTransaction tx) => All<AccountUser>(db, tx, "auth_users")
        .Where(user => !user.Disabled).Select(user => AccountCrypto.Hash(user.PublicKey))
        .Concat(All<AccountInvite>(db, tx, "auth_invites").Where(invite => !invite.Used && invite.ExpiresAtUtc > DateTimeOffset.UtcNow)
            .Select(invite => AccountCrypto.Hash(invite.PublicKey))).ToHashSet(StringComparer.Ordinal);
    private SqliteConnection Open() { var db = new SqliteConnection(_connection); db.Open(); return db; }
    private static T? Load<T>(SqliteConnection db, SqliteTransaction? tx, string table, string id)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = $"SELECT json FROM {table} WHERE id=$id"; command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<T>(value, Json) : default;
    }
    private static void Save<T>(SqliteConnection db, SqliteTransaction? tx, string table, string id, T value)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = $"INSERT INTO {table}(id,json) VALUES($id,$json) ON CONFLICT(id) DO UPDATE SET json=excluded.json";
        command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(value, Json)); command.ExecuteNonQuery();
    }
    private static T[] All<T>(SqliteConnection db, SqliteTransaction? tx, string table, string suffix = "")
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = $"SELECT json FROM {table} {suffix}";
        using var reader = command.ExecuteReader(); var result = new List<T>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), Json)!);
        return result.ToArray();
    }
    private static void SaveSession(SqliteConnection db, SqliteTransaction tx, StoredSession session)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO auth_sessions VALUES($id,$json,$expires,$revoked) ON CONFLICT(id) DO UPDATE SET json=excluded.json,revoked=excluded.revoked";
        command.Parameters.AddWithValue("$id", session.Claims.SessionId.ToString());
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(session, Json));
        command.Parameters.AddWithValue("$expires", session.Claims.ExpiresAtUtc.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$revoked", session.Revoked ? 1 : 0); command.ExecuteNonQuery();
    }
    private AccountSession? Validate(SqliteConnection db, SqliteTransaction? tx, string token)
    {
        var claims = AccountCrypto.ReadSession(token, IssuerPublicKey, InstanceId);
        if (claims is null) return null;
        var session = Load<StoredSession>(db, tx, "auth_sessions", claims.SessionId.ToString());
        var user = Load<AccountUser>(db, tx, "auth_users", claims.UserId.ToString());
        return session is { Revoked: false } && session.Claims == claims && user is { Disabled: false } &&
            user.Role == claims.Role && user.PublicKey == claims.PublicKey ? claims : null;
    }
    public AccountSession? ValidateSession(string token)
    { lock (_gate) { using var db = Open(); return Validate(db, null, token); } }
    public bool VerifyControl(ControlRequest request)
    {
        if (request.Proof is not { } proof) return false;
        var claims = ValidateSession(proof.SessionToken);
        return claims is { Role: "owner" or "operator" } && AccountCrypto.VerifyCommand(request, claims);
    }
    public string ExportDirectory()
    {
        lock (_gate)
        {
            using var db = Open();
            var users = All<AccountUser>(db, null, "auth_users").Where(user => !user.Disabled).ToArray();
            var active = All<StoredSession>(db, null, "auth_sessions", $"WHERE revoked=0 AND expires>{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}")
                .Where(session => users.Any(user => user.Id == session.Claims.UserId && user.Role == session.Claims.Role)).Select(session => session.Claims.SessionId).ToArray();
            var keys = users.Select(user => AccountCrypto.Hash(user.PublicKey)).Concat(All<AccountInvite>(db, null, "auth_invites")
                .Where(invite => !invite.Used && invite.ExpiresAtUtc > DateTimeOffset.UtcNow).Select(invite => AccountCrypto.Hash(invite.PublicKey))).Distinct().ToArray();
            return AccountCrypto.Issue(new SessionDirectory(InstanceId, OwnerId, DateTimeOffset.UtcNow, active, keys), _issuer, "ServerPanel/directory/v1");
        }
    }
    public static bool ValidOperation(AccountOperation op, Guid instanceId) => op is not null && op.Id != Guid.Empty && op.InstanceId == instanceId &&
        op.Kind is { Length: > 0 and <= 32 } && op.Data is { Length: <= 16384 } && op.PublicKey is { Length: <= 256 } &&
        op.ReceiptHash is { Length: 64 } && op.SessionToken?.Length is not > 4096 && op.Signature is { Length: <= 128 } && AccountCrypto.VerifyOperation(op);
    public AccountReply Handle(AccountOperation op, string source)
    {
        var reply = HandleCore(op, source);
        lock (_gate)
        {
            if (reply.Status == "Failed" && op?.PublicKey is not null && _knownKeys.Contains(AccountCrypto.Hash(op.PublicKey)) && ValidOperation(op, InstanceId))
            {
                using var db = Open(); using var tx = db.BeginTransaction();
                var user = All<AccountUser>(db, tx, "auth_users").FirstOrDefault(user => user.PublicKey == op.PublicKey && !user.Disabled);
                var presented = op.SessionToken is null ? null : AccountCrypto.Read<AccountSession>(op.SessionToken, IssuerPublicKey, "ServerPanel/session/v1");
                if (user is not null) Audit(db, tx, user.Id, presented?.UserId == user.Id ? presented.SessionId : null, op.Id, "account:" + op.Kind, reply.Error ?? "denied", source);
                tx.Commit();
            }
            return reply with { Confirmation = AccountCrypto.Issue(reply with { Confirmation = null }, _issuer, "ServerPanel/account-reply/v1") };
        }
    }
    private AccountReply HandleCore(AccountOperation op, string source)
    {
        if (!ValidOperation(op, InstanceId)) return new(op?.Id ?? Guid.Empty, "Failed", Error: "invalid-proof");
        lock (_gate)
        {
            if (!_knownKeys.Contains(AccountCrypto.Hash(op.PublicKey))) return new(op.Id, "Failed", Error: "denied");
            using var db = Open(); using var tx = db.BeginTransaction();
            if (_nextCleanup <= DateTimeOffset.UtcNow)
            {
                using var cleanup = db.CreateCommand(); cleanup.Transaction = tx;
                cleanup.CommandText = "DELETE FROM auth_operations WHERE expires<$now; DELETE FROM auth_challenges WHERE json_extract(json,'$.expiresAtUtc')<$time; DELETE FROM auth_invites WHERE json_extract(json,'$.expiresAtUtc')<$old; DELETE FROM auth_sessions WHERE expires<$oldEpoch";
                cleanup.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()); cleanup.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
                cleanup.Parameters.AddWithValue("$old", DateTimeOffset.UtcNow.AddDays(-1).ToString("O")); cleanup.Parameters.AddWithValue("$oldEpoch", DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds()); cleanup.ExecuteNonQuery();
            }
            var digest = AccountCrypto.Hash(JsonSerializer.Serialize(op with { Signature = "" }, Json));
            var cached = Load<CachedOperation>(db, tx, "auth_operations", op.Id.ToString());
            if (cached is not null)
            {
                if (cached.Digest != digest) return new(op.Id, "Failed", Error: "id-conflict");
                tx.Commit(); _nextCleanup = DateTimeOffset.UtcNow.AddMinutes(1); return cached.Reply;
            }
            if (op.ExpiresAtUtc <= DateTimeOffset.UtcNow || op.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(60)) return new(op.Id, "Failed", Error: "expired-operation");
            using (var capacity = db.CreateCommand())
            { capacity.Transaction = tx; capacity.CommandText = "SELECT count(*) FROM auth_operations"; if (Convert.ToInt64(capacity.ExecuteScalar()) >= 10_000) return new(op.Id, "Failed", Error: "operation-capacity"); }
            Guid? actor = null; Guid? sessionId = null;
            try
            {
                using var document = JsonDocument.Parse(op.Data); var data = document.RootElement;
                object? result;
                if (op.Kind == "redeem")
                {
                    var hash = AccountCrypto.Hash(data.GetProperty("invitationToken").GetString()!);
                    var invite = Load<AccountInvite>(db, tx, "auth_invites", hash);
                    if (invite is null || invite.Used || invite.ExpiresAtUtc <= DateTimeOffset.UtcNow || invite.PublicKey != op.PublicKey)
                        return new(op.Id, "Failed", Error: "denied");
                    if (All<AccountUser>(db, tx, "auth_users").Any(user => !user.Disabled && user.PublicKey == op.PublicKey)) return new(op.Id, "Failed", Error: "already-member");
                    if (All<AccountUser>(db, tx, "auth_users").Length >= 128) return new(op.Id, "Failed", Error: "account-capacity");
                    var user = new AccountUser(Guid.NewGuid(), invite.Name, invite.Role, invite.PublicKey);
                    Save(db, tx, "auth_users", user.Id.ToString(), user);
                    Save(db, tx, "auth_invites", hash, invite with { Used = true }); actor = user.Id;
                    result = new { userId = user.Id, user.Name, user.Role };
                }
                else if (op.Kind == "challenge")
                {
                    var user = Load<AccountUser>(db, tx, "auth_users", data.GetProperty("userId").GetGuid().ToString());
                    if (user is null || user.Disabled || user.PublicKey != op.PublicKey) return new(op.Id, "Failed", Error: "denied");
                    actor = user.Id;
                    var id = Guid.NewGuid(); var nonce = AccountCrypto.Secret();
                    Save(db, tx, "auth_challenges", id.ToString(), new AccountChallenge(user.Id, AccountCrypto.Hash(nonce), DateTimeOffset.UtcNow.AddMinutes(2)));
                    result = new { challengeId = id, nonce };
                }
                else if (op.Kind == "login")
                {
                    var id = data.GetProperty("challengeId").GetGuid();
                    var challenge = Load<AccountChallenge>(db, tx, "auth_challenges", id.ToString());
                    var user = challenge is null ? null : Load<AccountUser>(db, tx, "auth_users", challenge.UserId.ToString());
                    if (challenge is null || challenge.Used || challenge.ExpiresAtUtc <= DateTimeOffset.UtcNow || user is null || user.Disabled ||
                        user.PublicKey != op.PublicKey || challenge.NonceHash != AccountCrypto.Hash(data.GetProperty("nonce").GetString()!)) return new(op.Id, "Failed", Error: "denied");
                    actor = user.Id;
                    if (All<StoredSession>(db, tx, "auth_sessions", $"WHERE revoked=0 AND expires>{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}").Length >= 512)
                        return new(op.Id, "Failed", Error: "session-capacity");
                    var device = data.GetProperty("device").GetString() ?? "";
                    if (device.Length is < 1 or > 80) return new(op.Id, "Failed", Error: "invalid-device");
                    var claims = new AccountSession(InstanceId, user.Id, Guid.NewGuid(), user.Role, user.PublicKey, DateTimeOffset.UtcNow.AddMinutes(_sessionMinutes));
                    SaveSession(db, tx, new(claims, device)); sessionId = claims.SessionId;
                    Save(db, tx, "auth_challenges", id.ToString(), challenge with { Used = true });
                    result = new { token = AccountCrypto.Issue(claims, _issuer, "ServerPanel/session/v1"), sessionId = claims.SessionId, claims.ExpiresAtUtc, claims.Role };
                }
                else
                {
                    var claims = op.SessionToken is null ? null : Validate(db, tx, op.SessionToken);
                    if (claims is null || claims.PublicKey != op.PublicKey) return new(op.Id, "Failed", Error: "denied");
                    actor = claims.UserId; sessionId = claims.SessionId;
                    if (op.Kind == "sessions") result = All<StoredSession>(db, tx, "auth_sessions", "ORDER BY rowid DESC")
                        .Where(session => claims.Role == "owner" || session.Claims.UserId == actor)
                        .Take(128)
                        .Select(session => new { session.Claims.SessionId, session.Claims.UserId, session.Device, session.Claims.ExpiresAtUtc, session.Revoked });
                    else if (op.Kind == "revoke")
                    {
                        var target = Load<StoredSession>(db, tx, "auth_sessions", data.GetProperty("sessionId").GetGuid().ToString());
                        if (target is null || claims.Role != "owner" && target.Claims.UserId != actor) return new(op.Id, "Failed", Error: "denied");
                        SaveSession(db, tx, target with { Revoked = true }); result = new { revoked = target.Claims.SessionId };
                    }
                    else if (op.Kind == "revoke-all")
                    {
                        var target = data.TryGetProperty("userId", out var userIdValue) ? userIdValue.GetGuid() : claims.UserId;
                        if (target != claims.UserId && claims.Role != "owner") return new(op.Id, "Failed", Error: "denied");
                        foreach (var session in All<StoredSession>(db, tx, "auth_sessions").Where(session => session.Claims.UserId == target)) SaveSession(db, tx, session with { Revoked = true });
                        result = new { revokedUserSessions = target };
                    }
                    else
                    {
                        if (claims.Role != "owner") return new(op.Id, "Failed", Error: "denied");
                        switch (op.Kind)
                        {
                            case "invite":
                                var key = data.GetProperty("publicKey").GetString()!;
                                using (var parsed = AccountCrypto.OpenPublicKey(key)) if (AccountCrypto.PublicKey(parsed) != key) return new(op.Id, "Failed", Error: "noncanonical-key");
                                var role = data.GetProperty("role").GetString()!; var name = data.GetProperty("name").GetString()!;
                                if (role is not ("viewer" or "operator") || name.Length is < 1 or > 80) return new(op.Id, "Failed", Error: "invalid-invite");
                                if (All<AccountInvite>(db, tx, "auth_invites").Count(invite => !invite.Used && invite.ExpiresAtUtc > DateTimeOffset.UtcNow) >= 128)
                                    return new(op.Id, "Failed", Error: "invite-capacity");
                                var secret = AccountCrypto.Secret(); var expires = DateTimeOffset.UtcNow.AddHours(_invitationHours);
                                Save(db, tx, "auth_invites", AccountCrypto.Hash(secret), new AccountInvite(key, name, role, expires));
                                result = new { invitationToken = secret, expiresAtUtc = expires }; break;
                            case "users": result = All<AccountUser>(db, tx, "auth_users"); break;
                            case "disable-user":
                                var userId = data.GetProperty("userId").GetGuid();
                                var user = Load<AccountUser>(db, tx, "auth_users", userId.ToString());
                                if (user is null || userId == OwnerId) return new(op.Id, "Failed", Error: "denied");
                                Save(db, tx, "auth_users", userId.ToString(), user with { Disabled = true });
                                foreach (var session in All<StoredSession>(db, tx, "auth_sessions").Where(session => session.Claims.UserId == userId)) SaveSession(db, tx, session with { Revoked = true });
                                foreach (var invite in All<AccountInvite>(db, tx, "auth_invites").Where(invite => invite.PublicKey == user.PublicKey && !invite.Used))
                                {
                                    using var revokeInvite = db.CreateCommand(); revokeInvite.Transaction = tx;
                                    revokeInvite.CommandText = "UPDATE auth_invites SET json=json_set(json,'$.used',json('true')) WHERE json_extract(json,'$.publicKey')=$key";
                                    revokeInvite.Parameters.AddWithValue("$key", user.PublicKey); revokeInvite.ExecuteNonQuery();
                                }
                                result = new { disabled = userId }; break;
                            case "audit":
                                var after = data.TryGetProperty("after", out var afterValue) ? afterValue.GetInt64() : 0;
                                using (var query = db.CreateCommand())
                                {
                                    query.Transaction = tx; query.CommandText = "SELECT json FROM auth_audit WHERE id>$after ORDER BY id LIMIT 100"; query.Parameters.AddWithValue("$after", after);
                                    using var reader = query.ExecuteReader(); var rows = new List<AccountAudit>(); while (reader.Read()) rows.Add(JsonSerializer.Deserialize<AccountAudit>(reader.GetString(0), Json)!);
                                    result = rows;
                                }
                                break;
                            default: return new(op.Id, "Failed", Error: "unknown-operation");
                        }
                    }
                }
                var reply = new AccountReply(op.Id, "Complete", JsonSerializer.Serialize(result, Json));
                Save(db, tx, "auth_operations", op.Id.ToString(), new CachedOperation(digest, op.ReceiptHash, reply));
                using (var expiration = db.CreateCommand())
                { expiration.Transaction = tx; expiration.CommandText = "UPDATE auth_operations SET expires=$expires WHERE id=$id";
                    expiration.Parameters.AddWithValue("$expires", DateTimeOffset.UtcNow.AddHours(24).ToUnixTimeSeconds()); expiration.Parameters.AddWithValue("$id", op.Id.ToString()); expiration.ExecuteNonQuery(); }
                Audit(db, tx, actor, sessionId, op.Id, "account:" + op.Kind, "complete", source);
                var known = KnownKeys(db, tx); tx.Commit(); _knownKeys = known; _nextCleanup = DateTimeOffset.UtcNow.AddMinutes(1); return reply;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or CryptographicException or ArgumentException)
            { return new(op.Id, "Failed", Error: "invalid-operation"); }
        }
    }
    public AccountReply? Receipt(Guid id, string secret)
    {
        lock (_gate)
        {
            using var db = Open(); var cached = Load<CachedOperation>(db, null, "auth_operations", id.ToString());
            return cached?.ReceiptHash == AccountCrypto.Hash(secret) ? cached.Reply with
            { Confirmation = AccountCrypto.Issue(cached.Reply with { Confirmation = null }, _issuer, "ServerPanel/account-reply/v1") } : null;
        }
    }
    public void AuditCommand(ControlRequest request, string outcome, string source)
    {
        var proof = request.Proof;
        var claims = proof is null ? null : AccountCrypto.Read<AccountSession>(proof.SessionToken, IssuerPublicKey, "ServerPanel/session/v1");
        if (claims is null || claims.InstanceId != InstanceId || !AccountCrypto.VerifyCommand(request, claims)) claims = null;
        lock (_gate) { using var db = Open(); using var tx = db.BeginTransaction();
            Audit(db, tx, claims?.UserId, claims?.SessionId, request.RequestId, "command:" + request.TargetKind + ":" + request.Action, outcome, source, request.ServiceId); tx.Commit(); }
    }
    public ControlResult Confirm(ControlResult result)
    { lock (_gate) return result with { Confirmation = AccountCrypto.Issue(result with { Confirmation = null }, _issuer, "ServerPanel/control-reply/v1") }; }
    public PanelSnapshot ConfirmSnapshot(PanelSnapshot snapshot)
    { lock (_gate) return AccountCrypto.SignSnapshot(snapshot, _issuer); }
    private static void Audit(SqliteConnection db, SqliteTransaction tx, Guid? user, Guid? session, Guid? request, string kind, string outcome, string source, string? targetId = null)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT json FROM auth_audit ORDER BY id DESC LIMIT 1";
        var previous = command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<AccountAudit>(json, Json) : null;
        var row = new AccountAudit((previous?.Id ?? 0) + 1, DateTimeOffset.UtcNow, user, session, request, kind, outcome, source, previous?.Hash ?? "", "", targetId);
        row = row with { Hash = AccountCrypto.Hash(JsonSerializer.Serialize(row, Json)) };
        command.CommandText = "INSERT INTO auth_audit(id,json) VALUES($id,$json)";
        command.Parameters.AddWithValue("$id", row.Id); command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(row, Json)); command.ExecuteNonQuery();
    }
    private sealed record CachedOperation(string Digest, string ReceiptHash, AccountReply Reply);
    public void Dispose() => _issuer.Dispose();
}
