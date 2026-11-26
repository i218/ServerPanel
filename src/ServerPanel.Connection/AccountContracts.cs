namespace ServerPanel.Connection;

public sealed record SignedDocument(string Payload, string Signature);
public sealed record AccountSession(Guid InstanceId, Guid UserId, Guid SessionId, string Role,
    string PublicKey, DateTimeOffset ExpiresAtUtc);
public sealed record SessionDirectory(Guid InstanceId, Guid OwnerId, DateTimeOffset CreatedAtUtc, Guid[] ActiveSessions, string[] AuthorizedKeyHashes);
public sealed record CommandProof(string SessionToken, string Signature);
public sealed record AccountOperation(Guid Id, Guid InstanceId, string Kind, string Data,
    DateTimeOffset ExpiresAtUtc, string PublicKey, string ReceiptHash, string? SessionToken, string Signature);
public sealed record AccountSubmission(AccountOperation Operation, string ReceiptToken);
public sealed record AccountReply(Guid Id, string Status, string? Data = null, string? Error = null, string? Confirmation = null);
public sealed record RelayAccountExchange(Guid InstanceId, Guid SessionId, AccountReply[] Results);
public sealed record RelayAccountReply(AccountOperation[] Operations);
public sealed record AccountServerInfo(Guid InstanceId, Guid OwnerId, string IssuerPublicKey);
