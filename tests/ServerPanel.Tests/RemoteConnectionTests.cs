using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ServerPanel.App.Models;
using ServerPanel.App.Services;
using ServerPanel.Connection;

namespace ServerPanel.Tests;

public sealed class RemoteConnectionTests
{
    private const string Token = "abcdefghijklmnopqrstuvwxyz0123456789_ABCDEFG";
    private static readonly Guid Identity = Guid.Parse("d878b5e1-4622-4cff-92a3-3863bb9ed966");

    [Fact]
    public async Task RemoteApiIsDisabledByDefaultAndBridgeStillWorks()
    {
        await using var server = new PanelApiServer(new HostRegistry(), 0);
        await server.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/v1/panel/info")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/hosts")).StatusCode);
    }

    [Fact]
    public async Task ReadApiAuthenticatesAndDoesNotExposeLaunchSecrets()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var store = new SqlitePanelStore(Path.Combine(directory, "panel.db"));
            using var manager = new ManagedServiceManager(store);
            // A stopped profile is enough to verify the remote projection; never launch a process.
            var profile = manager.AddExecutable(Environment.ProcessPath!);
            manager.UpdateLaunchSettings(profile.Id, "--secret=do-not-export", profile.WorkingDirectory, "Bots",
                false, 3, "", false, 3, [new ServiceEnvironmentVariable("PASSWORD", "do-not-export")]);
            var registry = new HostRegistry(store);
            var session = Guid.NewGuid().ToString("N");
            registry.RecordHeartbeat("test", new HeartbeatRequest("Bot", Address: "private-address", SessionId: session));
            await using var server = new PanelApiServer(registry, 0,
                new PanelRemoteOptions(Identity, Token, "https://panel.example.com"), manager);
            await server.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/panel/info")).StatusCode);
            http.DefaultRequestHeaders.Authorization = new("Bearer", Token + "bad");
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/panel/info")).StatusCode);
            http.DefaultRequestHeaders.Authorization = new("Bearer", Token);
            var response = await http.GetAsync("/api/v1/panel/snapshot");
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl!.NoStore);
            var json = await response.Content.ReadAsStringAsync();
            foreach (var forbidden in new[] { "do-not-export", "executablePath", "workingDirectory", "environmentVariables", "private-address", session })
                Assert.DoesNotContain(forbidden, json);
            var snapshot = JsonSerializer.Deserialize<PanelSnapshot>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(Identity, snapshot.InstanceId);
            Assert.Equal("Bot", Assert.Single(snapshot.Hosts).Name);
            Assert.Equal("Bots", Assert.Single(snapshot.Services).Category);
            using var connection = new PanelConnectionClient(new(Identity,
                [new(new Uri(server.ListeningAddress!), AllowPrivateHttp: true)]), () => Token);
            Assert.Equal("Bot", Assert.Single((await connection.GetSnapshotAsync()).Hosts).Name);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await http.PostAsJsonAsync("/api/v1/panel/snapshot", new { })).StatusCode);
            http.DefaultRequestHeaders.Add("Origin", "https://evil.example.com");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/panel/info")).StatusCode);
            http.DefaultRequestHeaders.Remove("Origin");
            using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/panel/snapshot");
            preflight.Headers.Add("Origin", "https://panel.example.com");
            preflight.Headers.Add("Access-Control-Request-Method", "GET");
            preflight.Headers.Add("Access-Control-Request-Headers", "authorization");
            using var cors = await http.SendAsync(preflight);
            Assert.Equal("https://panel.example.com", Assert.Single(cors.Headers.GetValues("Access-Control-Allow-Origin")));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task FallbackPinsIdentityAndPrefersLastSuccessfulRoute()
    {
        var hosts = new List<string>();
        var handler = new Handler((request, _) =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.Equal(Token, request.Headers.Authorization.Parameter);
            hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(request.RequestUri.Host == "first.example.com"
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Reply(request));
        });
        using var client = new PanelConnectionClient(Profile(), () => Token, handler);
        Assert.Equal(Identity, (await client.GetSnapshotAsync()).InstanceId);
        Assert.Equal(new[] { "first.example.com", "backup.example.com", "backup.example.com" }, hosts);
        hosts.Clear();
        await client.GetSnapshotAsync();
        Assert.All(hosts, host => Assert.Equal("backup.example.com", host));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task CredentialsAndRateLimitsDoNotTriggerFallback(int status)
    {
        var calls = 0;
        using var client = new PanelConnectionClient(Profile(), () => Token, new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status));
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetSnapshotAsync());
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WrongIdentityAndRedirectNeverContinue(bool wrongIdentity)
    {
        var calls = 0;
        using var client = new PanelConnectionClient(Profile(), () => Token, new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(wrongIdentity ? Json(new PanelInfo(1, Guid.NewGuid(), "1", ["snapshot"]))
                : new HttpResponseMessage(HttpStatusCode.Redirect));
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSnapshotAsync());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AttemptTimeoutFallsBackButCallerCancellationDoesNot()
    {
        using var client = new PanelConnectionClient(Profile(), () => Token, new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.Host == "first.example.com") await Task.Delay(Timeout.Infinite, ct);
            return Reply(request);
        }), TimeSpan.FromMilliseconds(100));
        Assert.Equal(Identity, (await client.GetSnapshotAsync()).InstanceId);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetSnapshotAsync(cancellation.Token));
    }

    [Theory]
    [InlineData("http://203.0.113.4", true, false)]
    [InlineData("http://10.0.0.4:5088", false, false)]
    [InlineData("http://10.0.0.4:5088", true, true)]
    [InlineData("http://[fd00::1]:5088", true, true)]
    [InlineData("https://203.0.113.4", false, true)]
    [InlineData("https://user:password@example.com", false, false)]
    [InlineData("https://example.com?token=secret", false, false)]
    [InlineData("https://example.com/subpath", false, false)]
    public void EndpointTransportPolicy(string address, bool allowHttp, bool valid)
    {
        var endpoint = new PanelEndpoint(new Uri(address), ConnectionRoute.Vpn, allowHttp);
        if (valid) PanelConnectionClient.ValidateEndpoint(endpoint);
        else Assert.Throws<ArgumentException>(() => PanelConnectionClient.ValidateEndpoint(endpoint));
    }

    [Fact]
    public void OptionsRejectUnsafeOriginsAndDoNotPrintToken()
    {
        Assert.Throws<ArgumentException>(() => new PanelRemoteOptions(Identity, Token, "*"));
        Assert.Throws<ArgumentException>(() => new PanelRemoteOptions(Identity, Token, "https://panel.example.com/"));
        Assert.Throws<ArgumentException>(() => new PanelRemoteOptions(Identity, "short"));
        Assert.DoesNotContain(Token, new PanelRemoteOptions(Identity, Token).ToString());
    }

    [Fact]
    public void ShareableProfileRoundTripsWithoutCredential()
    {
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(Profile(), jsonOptions);
        Assert.Contains("Relay", json);
        Assert.DoesNotContain(Token, json);
        var restored = JsonSerializer.Deserialize<PanelConnectionProfile>(json, jsonOptions)!;
        Assert.Equal(Identity, restored.InstanceId);
        Assert.Equal(ConnectionRoute.Relay, restored.Endpoints[1].Route);
        using var connection = new PanelConnectionClient(restored, () => Token);
    }

    private static PanelConnectionProfile Profile() => new(Identity,
        [new(new Uri("https://first.example.com")), new(new Uri("https://backup.example.com"), ConnectionRoute.Relay)]);
    private static HttpResponseMessage Reply(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.EndsWith("info")
        ? Json(new PanelInfo(1, Identity, "test", ["snapshot"]))
        : Json(new PanelSnapshot(Identity, DateTimeOffset.UtcNow, [], []));
    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
