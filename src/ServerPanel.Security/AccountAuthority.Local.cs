using Microsoft.Data.Sqlite;
using ServerPanel.Connection;

namespace ServerPanel.Security;

public sealed record LocalInvite(string Id, AccountInvite Invite);
public sealed record AccountAdministration(AccountUser[] Users, StoredSession[] Sessions, LocalInvite[] Invitations, AccountAudit[] Audit);

public sealed partial class AccountAuthority
{
    // Trusted local desktop administration only. Never expose this API on an HTTP/relay route.
    public AccountAdministration ReadLocalAdministration()
    {
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var command = db.CreateCommand(); command.Transaction = tx;
            command.CommandText = "SELECT id,json FROM auth_invites ORDER BY CASE WHEN json_extract(json,'$.used')=0 AND julianday(json_extract(json,'$.expiresAtUtc'))>julianday('now') THEN 0 ELSE 1 END,rowid DESC LIMIT 256";
            var invitations = new List<LocalInvite>();
            using (var reader = command.ExecuteReader()) while (reader.Read()) invitations.Add(new(reader.GetString(0), System.Text.Json.JsonSerializer.Deserialize<AccountInvite>(reader.GetString(1), Json)!));
            var result = new AccountAdministration(All<AccountUser>(db, tx, "auth_users"),
                All<StoredSession>(db, tx, "auth_sessions", "ORDER BY CASE WHEN revoked=0 AND expires>unixepoch() THEN 0 ELSE 1 END,rowid DESC LIMIT 1024"), invitations.ToArray(),
                All<AccountAudit>(db, tx, "auth_audit", "ORDER BY id DESC LIMIT 100"));
            tx.Commit(); return result;
        }
    }

    private T LocalChange<T>(string kind, Guid? target, Func<SqliteConnection, SqliteTransaction, T> change)
    {
        lock (_gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            var result = change(db, tx);
            Audit(db, tx, OwnerId, null, Guid.NewGuid(), "local:" + kind, "complete", "local-gui", target?.ToString());
            var known = KnownKeys(db, tx); tx.Commit(); _knownKeys = known;
            return result;
        }
    }

    public string CreateLocalInvitation(string publicKey, string name, string role) => LocalChange("invite", null, (db, tx) =>
    {
        using var key = AccountCrypto.OpenPublicKey(publicKey);
        publicKey = AccountCrypto.PublicKey(key); name = name.Trim();
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl) || role is not ("viewer" or "operator")) throw new ArgumentException("Enter a name (1–80 characters), P-256 public key and viewer/operator role.");
        if (All<AccountUser>(db, tx, "auth_users").Length >= 128 || All<AccountUser>(db, tx, "auth_users").Any(user => !user.Disabled && user.PublicKey == publicKey))
            throw new InvalidOperationException("Account limit reached or this key already belongs to an active account.");
        if (All<AccountInvite>(db, tx, "auth_invites").Count(invite => !invite.Used && invite.ExpiresAtUtc > DateTimeOffset.UtcNow) >= 128)
            throw new InvalidOperationException("Too many active invitations.");
        var token = AccountCrypto.Secret();
        Save(db, tx, "auth_invites", AccountCrypto.Hash(token), new AccountInvite(publicKey, name, role, DateTimeOffset.UtcNow.AddHours(_invitationHours)));
        return token;
    });

    public void CancelLocalInvitation(string id) => LocalChange("cancel-invite", null, (db, tx) =>
    {
        var invite = Load<AccountInvite>(db, tx, "auth_invites", id) ?? throw new ArgumentException("Select an invitation.");
        Save(db, tx, "auth_invites", id, invite with { Used = true }); return true;
    });

    public void UpdateLocalUser(Guid id, string name, string role, bool disabled) => LocalChange("update-user", id, (db, tx) =>
    {
        var user = Load<AccountUser>(db, tx, "auth_users", id.ToString()) ?? throw new ArgumentException("Select an account.");
        name = name.Trim();
        if (id == OwnerId || name.Length is < 1 or > 80 || name.Any(char.IsControl) || role is not ("viewer" or "operator"))
            throw new ArgumentException("Owner identity is fixed. Other accounts require a name and viewer/operator role.");
        Save(db, tx, "auth_users", id.ToString(), user with { Name = name, Role = role, Disabled = disabled });
        if (disabled || role != user.Role)
            foreach (var session in All<StoredSession>(db, tx, "auth_sessions").Where(session => session.Claims.UserId == id)) SaveSession(db, tx, session with { Revoked = true });
        if (disabled)
        {
            using var cancel = db.CreateCommand(); cancel.Transaction = tx;
            cancel.CommandText = "UPDATE auth_invites SET json=json_set(json,'$.used',json('true')) WHERE json_extract(json,'$.publicKey')=$key";
            cancel.Parameters.AddWithValue("$key", user.PublicKey); cancel.ExecuteNonQuery();
        }
        return true;
    });

    public void RevokeLocalSession(Guid id) => LocalChange("revoke-session", id, (db, tx) =>
    {
        var session = Load<StoredSession>(db, tx, "auth_sessions", id.ToString()) ?? throw new ArgumentException("Select a session.");
        SaveSession(db, tx, session with { Revoked = true }); return true;
    });

    public void RevokeLocalUserSessions(Guid id) => LocalChange("revoke-user-sessions", id, (db, tx) =>
    {
        if (Load<AccountUser>(db, tx, "auth_users", id.ToString()) is null) throw new ArgumentException("Select an account.");
        foreach (var session in All<StoredSession>(db, tx, "auth_sessions").Where(session => session.Claims.UserId == id)) SaveSession(db, tx, session with { Revoked = true });
        return true;
    });
}
