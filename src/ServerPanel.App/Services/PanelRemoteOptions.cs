using System.Security.Cryptography;
using System.Text;
using ServerPanel.Connection;

namespace ServerPanel.App.Services;

/// <summary>Opt-in read access. Deliberately not part of serialized update/login configuration.</summary>
public sealed class PanelRemoteOptions
{
    private readonly byte[] _tokenHash;
    public Guid InstanceId { get; }
    public IReadOnlyList<string> Origins { get; }
    public BearerKey? ControlKey { get; }

    public PanelRemoteOptions(Guid instanceId, string token, params string[] origins)
        : this(instanceId, token, origins, null) { }
    public PanelRemoteOptions(Guid instanceId, string token, string[] origins, string? controlToken)
    {
        if (instanceId == Guid.Empty) throw new ArgumentException("A stable non-empty instance UUID is required.");
        if (token.Length is < 43 or > 512 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("The remote read token must contain 43–512 base64url characters.");
        foreach (var origin in origins)
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || uri.GetLeftPart(UriPartial.Authority) != origin ||
                uri.UserInfo.Length != 0)
                throw new ArgumentException("CORS origins must be exact HTTPS origins without a trailing slash.");
        }
        InstanceId = instanceId;
        Origins = Array.AsReadOnly(origins.Distinct(StringComparer.Ordinal).ToArray());
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        if (controlToken is not null)
        {
            if (controlToken == token) throw new ArgumentException("Reader and control keys must be distinct.");
            ControlKey = new(controlToken);
        }
    }

    public bool Authorizes(string authorization)
    {
        const string prefix = "Bearer ";
        if (!authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || authorization.Length > 520) return false;
        return CryptographicOperations.FixedTimeEquals(_tokenHash,
            SHA256.HashData(Encoding.UTF8.GetBytes(authorization[prefix.Length..])));
    }

    public static PanelRemoteOptions? FromEnvironment()
    {
        var token = Environment.GetEnvironmentVariable("SERVERPANEL_REMOTE_READ_TOKEN");
        var accounts = Environment.GetEnvironmentVariable("SERVERPANEL_ACCOUNTS_OWNER_KEY") is not null;
        if (accounts && Environment.GetEnvironmentVariable("SERVERPANEL_DIRECT_ACCOUNTS_ENABLED") == "false") return null;
        if (accounts && string.IsNullOrEmpty(token)) token = AccountCrypto.Secret();
        if (string.IsNullOrEmpty(token)) return null;
        if (!Guid.TryParse(Environment.GetEnvironmentVariable("SERVERPANEL_INSTANCE_ID"), out var instanceId))
            throw new InvalidOperationException("SERVERPANEL_INSTANCE_ID must be a stable UUID when remote reading is enabled.");
        var origins = (Environment.GetEnvironmentVariable("SERVERPANEL_WEB_ORIGINS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new PanelRemoteOptions(instanceId, token, origins, accounts ? null : Environment.GetEnvironmentVariable("SERVERPANEL_CONTROL_TOKEN"));
    }
}
