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

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
