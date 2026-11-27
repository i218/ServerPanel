using System.Security.Cryptography;
using System.Text.Json;
using ServerPanel.Connection;
using ServerPanel.Security;

namespace ServerPanel.App.Services;

public sealed record RemoteAccessSettings(bool AccountsEnabled, bool DirectEnabled, string InstanceId, string OwnerPublicKey,
    string WebOrigins, string RelayUrls, string AgentToken, bool AllowPrivateHttp, int PerIpLimit = 600, int GlobalLimit = 6000,
    int SessionMinutes = 15, int InvitationHours = 24)
{
    private static string Value(string key) => Environment.GetEnvironmentVariable(key) ?? "";
    public static RemoteAccessSettings FromEnvironment() => new(Value("SERVERPANEL_ACCOUNTS_OWNER_KEY").Length != 0,
        Value("SERVERPANEL_DIRECT_ACCOUNTS_ENABLED") != "false", Value("SERVERPANEL_INSTANCE_ID").Trim(), Value("SERVERPANEL_ACCOUNTS_OWNER_KEY").Trim(),
        Value("SERVERPANEL_WEB_ORIGINS"), Value("SERVERPANEL_RELAY_URLS"), Value("SERVERPANEL_RELAY_AGENT_TOKEN"),
        Value("SERVERPANEL_RELAY_ALLOW_PRIVATE_HTTP") == "true", ReadNumber("SERVERPANEL_PREAUTH_PER_IP", 600), ReadNumber("SERVERPANEL_PREAUTH_GLOBAL", 6000),
        ReadNumber("SERVERPANEL_ACCOUNT_SESSION_MINUTES", 15), ReadNumber("SERVERPANEL_ACCOUNT_INVITATION_HOURS", 24));
    private static int ReadNumber(string key, int fallback) => Value(key).Length == 0 ? fallback : int.Parse(Value(key), System.Globalization.CultureInfo.InvariantCulture);
    public void Validate(bool identityLocked, RemoteAccessSettings current)
    {
        if (PerIpLimit is < 10 or > 60000 || GlobalLimit < PerIpLimit || GlobalLimit > 600000 || SessionMinutes is < 5 or > 120 || InvitationHours is < 1 or > 168)
            throw new ArgumentException("Limits: 10–60000/IP/min; total ≥ per-IP and ≤600000. Sessions: 5–120 minutes; invitations: 1–168 hours.");
        if (identityLocked && (!AccountsEnabled || InstanceId != current.InstanceId || OwnerPublicKey != current.OwnerPublicKey))
            throw new InvalidOperationException("An enrolled installation cannot disable accounts or replace its identity here.");
        if (AccountsEnabled)
        {
            if (!Guid.TryParse(InstanceId, out var id) || id == Guid.Empty) throw new ArgumentException("Enter a permanent installation UUID.");
            try { using var key = AccountCrypto.OpenPublicKey(OwnerPublicKey); }
            catch (Exception error) when (error is CryptographicException or FormatException) { throw new ArgumentException("Enter a valid P-256 owner public key (Base64 SPKI).", error); }
            _ = new PanelRemoteOptions(id, AccountCrypto.Secret(), Split(WebOrigins), null);
        }
        if (RelayUrls.Length > 0)
        {
            if (!AccountsEnabled && (!Guid.TryParse(InstanceId, out var id) || id == Guid.Empty)) throw new ArgumentException("Relay requires an installation UUID.");
            _ = new BearerKey(AgentToken);
            var endpoints = Split(RelayUrls);
            if (endpoints.Length is < 1 or > 8 || endpoints.Distinct().Count() != endpoints.Length) throw new ArgumentException("Use 1–8 distinct relay origins.");
            foreach (var endpoint in endpoints) PanelConnectionClient.ValidateEndpoint(new(new Uri(endpoint), ConnectionRoute.Relay, AllowPrivateHttp));
        }
    }
    private static string[] Split(string text) => text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    public Dictionary<string, string?> EnvironmentValues() => new()
    {
        ["SERVERPANEL_ACCOUNTS_OWNER_KEY"] = AccountsEnabled ? OwnerPublicKey : null,
        ["SERVERPANEL_DIRECT_ACCOUNTS_ENABLED"] = DirectEnabled ? "true" : "false",
        ["SERVERPANEL_INSTANCE_ID"] = InstanceId.Length == 0 ? null : InstanceId,
        ["SERVERPANEL_WEB_ORIGINS"] = WebOrigins, ["SERVERPANEL_RELAY_URLS"] = RelayUrls,
        ["SERVERPANEL_RELAY_AGENT_TOKEN"] = AgentToken, ["SERVERPANEL_RELAY_ALLOW_PRIVATE_HTTP"] = AllowPrivateHttp ? "true" : "false",
        ["SERVERPANEL_PREAUTH_PER_IP"] = PerIpLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["SERVERPANEL_PREAUTH_GLOBAL"] = GlobalLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["SERVERPANEL_ACCOUNT_SESSION_MINUTES"] = SessionMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["SERVERPANEL_ACCOUNT_INVITATION_HOURS"] = InvitationHours.ToString(System.Globalization.CultureInfo.InvariantCulture)
    };
    public static string SettingsPath(string databasePath) => Path.Combine(databasePath + ".security-settings", "remote.dpapi");
    public static void ApplySaved(string databasePath)
    {
        var path = SettingsPath(databasePath);
        if (!File.Exists(path)) return;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Protected GUI settings require Windows DPAPI.");
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var settings = JsonSerializer.Deserialize<RemoteAccessSettings>(bytes) ?? throw new InvalidOperationException("Invalid protected settings.");
            settings.Validate(false, settings);
            foreach (var entry in settings.EnvironmentValues()) Environment.SetEnvironmentVariable(entry.Key, entry.Value);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public void Save(string databasePath, RemoteAccessSettings current)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Protected GUI settings require Windows DPAPI.");
        Validate(File.Exists(Path.Combine(databasePath + ".security", "accounts.db")), current);
        var path = SettingsPath(databasePath); SecurityStorage.PreparePrivateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temporary, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); File.Move(temporary, path, true); }
        finally { CryptographicOperations.ZeroMemory(bytes); if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
