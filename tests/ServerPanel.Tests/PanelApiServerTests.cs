using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using ServerPanel.App.Models;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class PanelApiServerTests
{
    [Fact]
    public async Task ApiPersistsHeartbeatAndReturnsHistory()
    {
        var testDirectory = Path.Combine(Path.GetTempPath(), "ServerPanel.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testDirectory);
        var port = GetFreePort();

        try
        {
            using var store = new SqlitePanelStore(Path.Combine(testDirectory, "serverpanel.db"));
            var registry = new HostRegistry(store);
            await using var server = new PanelApiServer(registry, port);
            await server.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var response = await client.PostAsJsonAsync("/api/hosts/api-test/heartbeat", new HeartbeatRequest(
                "API test", CpuPercent: 21, RequestsPerMinute: 45));
            response.EnsureSuccessStatusCode();

            var history = await client.GetFromJsonAsync<HeartbeatSample[]>("/api/hosts/api-test/history?limit=10");
            var sample = Assert.Single(history!);
            Assert.Equal(21, sample.CpuPercent);
            var health = await client.GetFromJsonAsync<Dictionary<string, string>>("/health");
            Assert.Equal("sqlite", health!["storage"]);
        }
        finally
        {
            Directory.Delete(testDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("attacker.example", false)]
    [InlineData("127.0.0.1.nip.io", false)]
    [InlineData("localhost.attacker.example", false)]
    public async Task LegacyApiAcceptsOnlyLoopbackHostHeaders(string host, bool allowed)
    {
        var registry = new HostRegistry();
        registry.RecordHeartbeat("rebind-test", new HeartbeatRequest("Rebind test"));
        await using var server = new PanelApiServer(registry, 0);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };

        using var read = new HttpRequestMessage(HttpMethod.Get, "/api/hosts");
        read.Headers.Host = host;
        using var readResponse = await client.SendAsync(read);
        using var command = new HttpRequestMessage(HttpMethod.Post, "/api/hosts/rebind-test/commands")
        {
            Content = JsonContent.Create(new CommandRequest("start")),
        };
        command.Headers.Host = host;
        using var commandResponse = await client.SendAsync(command);

        if (allowed)
        {
            Assert.Equal(HttpStatusCode.OK, readResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, commandResponse.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, readResponse.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, commandResponse.StatusCode);
            Assert.Empty(registry.GetCommandHistory("rebind-test", 10));
        }
    }

    [Fact]
    public async Task VersionedRoutesAreNotHostFiltered()
    {
        await using var server = new PanelApiServer(new HostRegistry(), 0);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.ListeningAddress!) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/panel/info");
        request.Headers.Host = "panel.example";
        using var response = await client.SendAsync(request);
        Assert.NotEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
