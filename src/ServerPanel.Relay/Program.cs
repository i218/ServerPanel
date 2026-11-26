using System.Net;

namespace ServerPanel.Relay;

public static class Program
{
    public static async Task<int> Main()
    {
        try
        {
            var options = RelayOptions.FromEnvironment();
            var address = Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_LISTEN_URL") ?? "";
            ValidateListenUrl(address, Environment.GetEnvironmentVariable("SERVERPANEL_RELAY_ALLOW_NETWORK_HTTP") == "true");
            await using var app = RelayHost.Build(options, address);
            await app.RunAsync();
            return 0;
        }
        catch (Exception)
        {
            // Never print configuration values or credentials during startup failures.
            Console.Error.WriteLine("Relay could not start. Check required UUID, distinct keys, listener/TLS configuration and port availability. See docs/relay.md.");
            return 1;
        }
    }

    public static void ValidateListenUrl(string value, bool allowNetworkHttp)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip))
            throw new ArgumentException("Specify one explicit listener IP origin.");
        if (uri.Scheme == "http" && !IPAddress.IsLoopback(ip) && !allowNetworkHttp)
            throw new ArgumentException("Non-loopback HTTP requires explicit trusted-proxy opt-in.");
    }
}
