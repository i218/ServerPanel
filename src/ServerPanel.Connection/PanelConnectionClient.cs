using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ServerPanel.Connection;

/// <summary>Ordered read-only failover. Credentials are supplied separately from the shareable profile.</summary>
public sealed partial class PanelConnectionClient : IDisposable
{
    private readonly PanelConnectionProfile _profile;
    private readonly Func<string> _token;
    private readonly HttpClient _http;
    private readonly TimeSpan _attemptTimeout;
    private int _preferred;
    private readonly string? _accountIssuer;

    public PanelConnectionClient(PanelConnectionProfile profile, Func<string> token,
        HttpMessageHandler? handler = null, TimeSpan? attemptTimeout = null, string? accountIssuerPublicKey = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.InstanceId == Guid.Empty || profile.Endpoints is null || profile.Endpoints.Count is < 1 or > 8)
            throw new ArgumentException("A panel identity and 1–8 trusted endpoints are required.");
        foreach (var endpoint in profile.Endpoints) ValidateEndpoint(endpoint);
        if (profile.Endpoints.Select(x => x.Address.AbsoluteUri).Distinct().Count() != profile.Endpoints.Count)
            throw new ArgumentException("Endpoints must be distinct.");
        _profile = profile with { Endpoints = profile.Endpoints.ToArray() };
        _token = token;
        _accountIssuer = accountIssuerPublicKey;
        if (_accountIssuer is not null) { using var key = AccountCrypto.OpenPublicKey(_accountIssuer); }
        _attemptTimeout = attemptTimeout ?? TimeSpan.FromSeconds(3);
        if (_attemptTimeout <= TimeSpan.Zero || _attemptTimeout > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(attemptTimeout));
        // Redirects must never forward a credential to a new address. TLS validation stays enabled.
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
    }

    public static void ValidateEndpoint(PanelEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(endpoint.Address);
        var uri = endpoint.Address;
        if (!uri.IsAbsoluteUri || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.AbsolutePath != "/" || !Enum.IsDefined(endpoint.Route))
            throw new ArgumentException("Use an absolute endpoint origin without credentials, path, query or fragment.");
        if (uri.Scheme == "https") return;
        if (uri.Scheme != "http" || !endpoint.AllowPrivateHttp ||
            !(uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
              IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) && IsPrivate(ip)))
            throw new ArgumentException("HTTPS is required; explicit private-IP/loopback HTTP is optional.");
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        var bytes = ip.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168
            : (bytes[0] & 0xfe) == 0xfc;
    }

    public async Task<PanelSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        Exception? last = null;
        var first = Volatile.Read(ref _preferred);
        for (var offset = 0; offset < _profile.Endpoints.Count; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = (first + offset) % _profile.Endpoints.Count;
            var endpoint = _profile.Endpoints[index];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_attemptTimeout);
            try
            {
                var info = await ReadAsync<PanelInfo>(endpoint, "info", deadline.Token).ConfigureAwait(false);
                if (info.ProtocolVersion != 1 || info.InstanceId != _profile.InstanceId ||
                    info.Capabilities is null || !info.Capabilities.Contains("snapshot"))
                    throw new InvalidOperationException("Endpoint panel identity or protocol does not match the profile.");
                var snapshot = await ReadAsync<PanelSnapshot>(endpoint, "snapshot", deadline.Token).ConfigureAwait(false);
                if (snapshot.InstanceId != _profile.InstanceId || snapshot.Hosts is null || snapshot.Services is null)
                    throw new InvalidOperationException("Snapshot does not match the connected panel.");
                if (_accountIssuer is not null && !AccountCrypto.VerifySnapshot(snapshot, _accountIssuer)) throw new InvalidOperationException("Invalid panel snapshot signature.");
                if (_accountIssuer is not null && (snapshot.CapturedAtUtc < DateTimeOffset.UtcNow.AddSeconds(-30) || snapshot.CapturedAtUtc > DateTimeOffset.UtcNow.AddSeconds(30)))
                    throw new HttpRequestException("Signed panel snapshot is stale.", null, HttpStatusCode.ServiceUnavailable);
                Volatile.Write(ref _preferred, index);
                return snapshot;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is null or HttpStatusCode.RequestTimeout ||
                                                       (int?)exception.StatusCode >= 500) { last = exception; }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested) { last = exception; }
        }
        // Do not echo endpoint URLs, credentials or response bodies into the diagnostic.
        throw new HttpRequestException("All configured panel routes are unavailable.", last);
    }

    private async Task<T> ReadAsync<T>(PanelEndpoint endpoint, string resource, CancellationToken cancellationToken)
    {
        var credential = _token();
        if (string.IsNullOrWhiteSpace(credential)) throw new InvalidOperationException("A panel access token is required.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.Address, $"api/v1/panel/{resource}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
            throw new InvalidOperationException("Panel endpoint redirects are not accepted.");
        response.EnsureSuccessStatusCode();
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Panel returned an empty response.");
        }
        catch (JsonException) { throw new InvalidOperationException("Panel returned an invalid response."); }
    }

    public void Dispose() => _http.Dispose();
}
