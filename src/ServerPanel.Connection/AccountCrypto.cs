using System.Globalization;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ServerPanel.Connection;

/// <summary>P-256/SHA-256 with explicit domains and fixed P1363 signatures; no algorithm negotiation.</summary>
public static class AccountCrypto
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string PublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    public static ECDsa OpenPublicKey(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 256) throw new CryptographicException("Invalid public key.");
        var key = ECDsa.Create();
        try
        {
            var bytes = Convert.FromBase64String(value);
            key.ImportSubjectPublicKeyInfo(bytes, out var read);
            if (read != bytes.Length || key.ExportParameters(false).Curve.Oid.Value != "1.2.840.10045.3.1.7")
                throw new CryptographicException("P-256 is required.");
            return key;
        }
        catch { key.Dispose(); throw; }
    }
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static Guid OwnerId(string publicKey) => new(SHA256.HashData(Convert.FromBase64String(publicKey)).AsSpan(0, 16));
    public static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] Bytes(string domain, params string?[] fields) => Encoding.UTF8.GetBytes(domain + "\n" + JsonSerializer.Serialize(fields, Json));
    private static string Sign(ECDsa key, byte[] bytes) => Convert.ToBase64String(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    private static bool Verify(string publicKey, byte[] bytes, string signature)
    {
        if (publicKey is null || signature is null) return false;
        try
        {
            if (signature.Length > 128) return false;
            using var key = OpenPublicKey(publicKey);
            return key.VerifyData(bytes, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException) { return false; }
    }
    private static string Time(DateTimeOffset value) => value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
    private static byte[] OperationBytes(AccountOperation op) => Bytes("ServerPanel/account-operation/v1",
        op.Id.ToString("N"), op.InstanceId.ToString("N"), op.Kind, op.Data, Time(op.ExpiresAtUtc), op.PublicKey, op.ReceiptHash, op.SessionToken);
    public static AccountOperation SignOperation(AccountOperation op, ECDsa key) => op with { Signature = Sign(key, OperationBytes(op)) };
    public static bool VerifyOperation(AccountOperation op) => Verify(op.PublicKey, OperationBytes(op), op.Signature);
    private static byte[] CommandBytes(ControlRequest request, string token) => Bytes("ServerPanel/command/v1",
        request.RequestId.ToString("N"), request.InstanceId.ToString("N"), request.PanelSessionId.ToString("N"),
        request.ServiceId, request.Action, request.ExpectedRuntimeId, Time(request.ExpiresAtUtc), request.TargetKind, token);
    public static ControlRequest SignCommand(ControlRequest request, string token, ECDsa key) => request with { Proof = new(token, Sign(key, CommandBytes(request, token))) };
    public static bool VerifyCommand(ControlRequest request, AccountSession session) => request.Proof is { } proof &&
        request.InstanceId == session.InstanceId && Verify(session.PublicKey, CommandBytes(request, proof.SessionToken), proof.Signature);
    public static string Issue<T>(T value, ECDsa key, string domain)
    {
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(value, Json));
        return payload + "." + Sign(key, Bytes(domain, payload));
    }
    public static T? Read<T>(string token, string issuerPublicKey, string domain) where T : class
    {
        if (token is null || issuerPublicKey is null) return null;
        try
        {
            // Audit/user-list replies can legitimately exceed a small session document.
            var maximum = domain == "ServerPanel/account-reply/v1" ? 256 * 1024 : 64 * 1024;
            if (token.Length > maximum) return null;
            var parts = token.Split('.');
            if (parts.Length != 2 || !Verify(issuerPublicKey, Bytes(domain, parts[0]), parts[1])) return null;
            return JsonSerializer.Deserialize<T>(Convert.FromBase64String(parts[0]), Json);
        }
        catch (Exception exception) when (exception is FormatException or JsonException or ArgumentException) { return null; }
    }
    public static AccountSession? ReadSession(string token, string issuer, Guid instanceId)
    {
        var session = Read<AccountSession>(token, issuer, "ServerPanel/session/v1");
        return session is { } && session.InstanceId == instanceId && session.SessionId != Guid.Empty && session.UserId != Guid.Empty &&
            session.Role is "owner" or "operator" or "viewer" && session.ExpiresAtUtc > DateTimeOffset.UtcNow ? session : null;
    }
    private static byte[] SnapshotBytes(PanelSnapshot snapshot)
    {
        var hierarchy = snapshot.Hosts.Any(host => host.ParentId is not null || host.SupportsBranchControl);
        var fields = new List<string?> { hierarchy ? "ServerPanel/snapshot/v2" : "ServerPanel/snapshot/v1", snapshot.InstanceId.ToString("N"),
            snapshot.CapturedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture), snapshot.ControlSessionId?.ToString("N"), snapshot.SessionDirectory,
            snapshot.Hosts.Length.ToString(CultureInfo.InvariantCulture) };
        static string Number(double value) => BitConverter.DoubleToInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);
        foreach (var host in snapshot.Hosts) fields.AddRange([host.Id, host.Name, host.Category, host.Health,
            host.LastSeenUtc.UtcTicks.ToString(CultureInfo.InvariantCulture), Number(host.CpuPercent), Number(host.MemoryMb),
            Number(host.RequestsPerMinute), Number(host.ErrorRatePercent), host.UptimeSeconds.ToString(CultureInfo.InvariantCulture), host.RuntimeId]);
        if (hierarchy) foreach (var host in snapshot.Hosts) fields.AddRange([host.ParentId, host.SupportsBranchControl ? "1" : "0"]);
        fields.Add(snapshot.Services.Length.ToString(CultureInfo.InvariantCulture));
        foreach (var service in snapshot.Services) fields.AddRange([service.Id, service.Name, service.Category, service.IsRunning ? "1" : "0", service.RuntimeId]);
        using var stream = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var field in fields)
        {
            var bytes = Encoding.UTF8.GetBytes(field ?? ""); BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            stream.Write(length); stream.Write(bytes);
        }
        return stream.ToArray();
    }
    public static PanelSnapshot SignSnapshot(PanelSnapshot snapshot, ECDsa key) => snapshot with { Signature = Sign(key, SnapshotBytes(snapshot)) };
    public static bool VerifySnapshot(PanelSnapshot snapshot, string issuer)
    {
        try { return snapshot.Signature is not null && Verify(issuer, SnapshotBytes(snapshot), snapshot.Signature); }
        catch (Exception exception) when (exception is NullReferenceException or ArgumentException or OverflowException) { return false; }
    }
}
