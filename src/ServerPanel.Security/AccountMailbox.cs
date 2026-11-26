using ServerPanel.Connection;

namespace ServerPanel.Security;

/// <summary>Bounded, short-lived relay mailbox. It has no authority to create users or sessions.</summary>
public sealed class AccountMailbox(Guid instanceId, string issuer, Func<SessionDirectory?> directory)
{
    private sealed record Entry(AccountOperation Operation, AccountReply Reply, DateTimeOffset CreatedAtUtc);
    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly object _gate = new();
    public AccountReply Submit(AccountSubmission submission)
    {
        var op = submission.Operation;
        if (!AccountAuthority.ValidOperation(op, instanceId) || submission.ReceiptToken.Length is < 32 or > 128 ||
            op.ReceiptHash != AccountCrypto.Hash(submission.ReceiptToken)) throw new UnauthorizedAccessException();
        lock (_gate)
        {
            Prune();
            if (_entries.TryGetValue(op.Id, out var existing))
            {
                if (existing.Operation != op) throw new ArgumentException("Operation ID conflict.");
                return existing.Reply;
            }
            var live = directory() ?? throw new AccountOfflineException();
            if (!live.AuthorizedKeyHashes.Contains(AccountCrypto.Hash(op.PublicKey))) throw new UnauthorizedAccessException();
            if (op.ExpiresAtUtc <= DateTimeOffset.UtcNow || op.ExpiresAtUtc > DateTimeOffset.UtcNow.AddSeconds(60)) throw new ArgumentException("Expired operation.");
            if (_entries.Count >= 128) throw new AccountCapacityException();
            var reply = new AccountReply(op.Id, "Pending");
            _entries[op.Id] = new(op, reply, DateTimeOffset.UtcNow);
            return reply;
        }
    }
    public AccountReply? Get(Guid id, string secret)
    {
        lock (_gate) { Prune(); return _entries.TryGetValue(id, out var entry) && entry.Operation.ReceiptHash == AccountCrypto.Hash(secret) ? entry.Reply : null; }
    }
    public RelayAccountReply Exchange(AccountReply[] results)
    {
        if (results is null || results.Length > 4) throw new ArgumentException("Invalid account result batch.");
        lock (_gate)
        {
            Prune();
            foreach (var result in results)
            {
                if (result is null || result.Confirmation is null) throw new UnauthorizedAccessException();
                var signed = AccountCrypto.Read<AccountReply>(result.Confirmation, issuer, "ServerPanel/account-reply/v1");
                if (signed != result with { Confirmation = null }) throw new UnauthorizedAccessException();
                if (_entries.TryGetValue(result.Id, out var entry)) _entries[result.Id] = entry with { Reply = result };
            }
            return new(_entries.Values.Where(entry => entry.Reply.Status == "Pending").Take(4).Select(entry => entry.Operation).ToArray());
        }
    }
    private void Prune()
    {
        foreach (var id in _entries.Where(pair => pair.Value.CreatedAtUtc < DateTimeOffset.UtcNow.AddMinutes(-5)).Select(pair => pair.Key).ToArray()) _entries.Remove(id);
    }
}
public sealed class AccountOfflineException : Exception;
public sealed class AccountCapacityException : Exception;
