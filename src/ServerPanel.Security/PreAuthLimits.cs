using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ServerPanel.Security;

public sealed class PreAuthLimits(int perAddress = 600, int total = 6000)
{
    public static PreAuthLimits FromEnvironment()
    {
        static int Read(string name, int fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : fallback;
        var perIp = Read("SERVERPANEL_PREAUTH_PER_IP", 600); var global = Read("SERVERPANEL_PREAUTH_GLOBAL", 6000);
        if (perIp is < 10 or > 60000 || global < perIp || global > 600000) throw new ArgumentException("Invalid pre-authentication limits.");
        return new(perIp, global);
    }
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _counts = new();
    private long _window = Environment.TickCount64;
    private int _total;
    public bool Admit(string address)
    {
        lock (_gate)
        {
            if (Environment.TickCount64 - _window >= 60_000) { _counts.Clear(); _total = 0; _window = Environment.TickCount64; }
            if (_total >= total || !_counts.ContainsKey(address) && _counts.Count >= 4096) return false;
            _counts.TryGetValue(address, out var count);
            if (count >= perAddress) return false;
            _total++;
            _counts[address] = count + 1;
            return true;
        }
    }
    public void Use(WebApplication app) => app.Use(async (context, next) =>
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/api/v1/panel") || path.StartsWithSegments("/api/v1/relay") || path.StartsWithSegments("/api/v1/accounts"))
        {
            // Only the actual socket peer is trusted, never caller-supplied X-Forwarded-For.
            if (!Admit(context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown"))
            {
                context.Response.StatusCode = 429;
                context.Response.Headers.RetryAfter = "60";
                context.Response.Headers.CacheControl = "no-store";
                return;
            }
        }
        await next(context);
    });
}
