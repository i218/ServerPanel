using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ServerPanel.App.Services;

namespace ServerPanel.Tests;

public sealed class PanelUpdateTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ServerPanel-update-tests-" + Guid.NewGuid().ToString("N"));
    private const string Name = "ServerPanel-2.0.0-win-x64.zip";
    private const string Url = GitHubReleaseClient.Repository + "/releases/download/v2.0.0/";

    public PanelUpdateTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task NewStableReleaseDownloadsAnonymouslyAndVerifiesBothChecksums()
    {
        var zip = CreateArchive();
        var handler = new FakeHttp(Metadata(zip), zip);
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);
        var release = await client.CheckAsync(new Version(1, 14, 0), default);
        Assert.NotNull(release);
        var executable = await client.PrepareAsync(release, _directory, default);
        Assert.Equal("MZ-test-new", File.ReadAllText(executable));
        Assert.Equal(3, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Null(request.Authorization));
        Assert.Equal("https://api.github.com/repos/i218/ServerPanel/releases/latest", handler.Requests[0].Url);
    }

    [Theory]
    [InlineData(2, 0, 0)]
    [InlineData(3, 0, 0)]
    [InlineData(2, 0, 1)]
    public async Task SameOrOlderReleaseNeverDownloads(int major, int minor, int build)
    {
        var handler = new FakeHttp(Metadata(CreateArchive()), []);
        using var http = new HttpClient(handler);
        Assert.Null(await new GitHubReleaseClient(http).CheckAsync(new Version(major, minor, build), default));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("v2.0.0-beta", false, false)]
    [InlineData("v2.0.0", true, false)]
    [InlineData("v2.0.0", false, true)]
    [InlineData("../../evil", false, false)]
    public async Task NonStableReleasesAreRejected(string tag, bool draft, bool prerelease)
    {
        using var http = new HttpClient(new FakeHttp(Metadata(CreateArchive(), tag, draft, prerelease), []));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
    }

    [Fact]
    public async Task UntrustedAssetUrlIsRejected()
    {
        var json = Metadata(CreateArchive()).Replace(Url, "https://example.com/");
        using var http = new HttpClient(new FakeHttp(json, []));
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
    }

    [Fact]
    public async Task CorruptedPackageNeverExtractsExecutable()
    {
        var original = CreateArchive();
        var handler = new FakeHttp(Metadata(original), Encoding.UTF8.GetBytes("corrupted"), Convert.ToHexString(SHA256.HashData(original)));
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);
        var release = await client.CheckAsync(new Version(1, 0, 0), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PrepareAsync(release!, _directory, default));
        Assert.False(File.Exists(Path.Combine(_directory, "new.exe")));
    }

    [Fact]
    public async Task ConflictingChecksumDoesNotDownloadPackage()
    {
        var original = CreateArchive();
        var handler = new FakeHttp(Metadata(original), original, new string('0', 64));
        using var http = new HttpClient(handler);
        var client = new GitHubReleaseClient(http);
        var release = await client.CheckAsync(new Version(1, 0, 0), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.PrepareAsync(release!, _directory, default));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("ServerPanel-2.0.0-win-x64/../evil.exe")]
    [InlineData("ServerPanel-2.0.0-win-x64/C:evil.exe")]
    [InlineData("ServerPanel-2.0.0-win-x64/sub\\evil.exe")]
    [InlineData("other/evil.exe")]
    [InlineData("ServerPanel-2.0.0-win-x64/ServerPanel.App.exe")]
    public void UnsafeAndDuplicateArchiveEntriesAreRejected(string extra)
    {
        var path = Path.Combine(_directory, "test.zip");
        File.WriteAllBytes(path, CreateArchive(extra));
        Assert.Throws<InvalidDataException>(() => GitHubReleaseClient.ExtractExecutable(path, new Version(2, 0, 0), _directory));
        Assert.False(File.Exists(Path.Combine(_directory, "new.exe")));
    }

    [Theory]
    [InlineData("1.0.0", "win-x64", false)]
    [InlineData("2.0.0", "linux-x64", false)]
    [InlineData("2.0.0", "win-x64", true)]
    public void ManifestMustMatchCleanRelease(string version, string runtime, bool dirty)
    {
        var path = Path.Combine(_directory, "test.zip");
        File.WriteAllBytes(path, CreateArchive(version: version, runtime: runtime, dirty: dirty));
        Assert.Throws<InvalidDataException>(() => GitHubReleaseClient.ExtractExecutable(path, new Version(2, 0, 0), _directory));
    }

    [Fact]
    public async Task NetworkFailureDoesNotCreatePayload()
    {
        using var http = new HttpClient(new FakeHttp("", [], status: HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<HttpRequestException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), default));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void InstallReplacesOnlyExecutableAndPreservesConfigurationOnRestart()
    {
        var plan = PreparePlan();
        ProcessStartInfo? restart = null;
        PanelUpdateInstaller.Install(plan, _directory, start => restart = start);
        Assert.Equal("new", File.ReadAllText(plan.Target));
        Assert.Equal("database", File.ReadAllText(plan.Configuration.DatabasePath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(plan.Target)!, "*.previous-*"));
        Assert.NotNull(restart);
        Assert.Equal(plan.Target, restart.FileName);
        Assert.Equal(new[] { "--after-update", plan.Configuration.DatabasePath, "5088", "30", "hidden" }, restart.ArgumentList);
    }

    [Fact]
    public void LaunchFailureRestoresPreviousExecutableAndRestartsIt()
    {
        var plan = PreparePlan();
        var launches = 0;
        Assert.Throws<IOException>(() => PanelUpdateInstaller.Install(plan, _directory, _ =>
        {
            launches++;
            if (launches == 1) throw new IOException("Simulated launch failure");
        }));
        Assert.Equal(2, launches);
        Assert.Equal("old", File.ReadAllText(plan.Target));
        Assert.Equal("database", File.ReadAllText(plan.Configuration.DatabasePath));
    }

    [Fact]
    public void ChangedPayloadOrExpiredPlanCannotReplaceApp()
    {
        var plan = PreparePlan();
        Assert.Throws<InvalidDataException>(() => PanelUpdateInstaller.ValidatePlan(plan with { CreatedAtUtc = DateTimeOffset.UtcNow.AddHours(-1) }, _directory));
        File.AppendAllText(Path.Combine(_directory, "new.exe"), "tampered");
        Assert.Throws<InvalidDataException>(() => PanelUpdateInstaller.Install(plan, _directory, _ => { }));
        Assert.Equal("old", File.ReadAllText(plan.Target));
    }

    [Fact]
    public void LockedExecutableRemainsUnchangedAndRestartIsAttempted()
    {
        var plan = PreparePlan();
        var attempted = false;
        using (var held = new FileStream(plan.Target, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => PanelUpdateInstaller.Install(plan, _directory, _ => attempted = true));
        Assert.True(attempted);
        Assert.Equal("old", File.ReadAllText(plan.Target));
        Assert.Equal("database", File.ReadAllText(plan.Configuration.DatabasePath));
    }

    [Fact]
    public void ChangedTargetCannotBeOverwrittenOrLaunched()
    {
        var plan = PreparePlan();
        File.AppendAllText(plan.Target, "changed");
        var launched = false;
        Assert.Throws<InvalidDataException>(() => PanelUpdateInstaller.Install(plan, _directory, _ => launched = true));
        Assert.False(launched);
        Assert.Equal("oldchanged", File.ReadAllText(plan.Target));
    }

    [Fact]
    public async Task CancellationCannotCreateAnInstallation()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        using var http = new HttpClient(new FakeHttp(Metadata(CreateArchive()), []));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitHubReleaseClient(http).CheckAsync(new Version(1, 0, 0), source.Token));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    private PanelUpdatePlan PreparePlan()
    {
        var installation = Path.Combine(_directory, "installation");
        Directory.CreateDirectory(installation);
        var target = Path.Combine(installation, "ServerPanel.App.exe");
        File.WriteAllText(target, "old");
        File.WriteAllText(Path.Combine(_directory, "new.exe"), "new");
        var database = Path.Combine(installation, "user-data.db");
        File.WriteAllText(database, "database");
        return new PanelUpdatePlan(target, PanelUpdateInstaller.Hash(target), PanelUpdateInstaller.Hash(Path.Combine(_directory, "new.exe")),
            Environment.ProcessId, DateTime.UtcNow.Ticks, DateTimeOffset.UtcNow, new PanelConfiguration(database, 5088, 30), true);
    }

    private static byte[] CreateArchive(string? extra = null, string version = "2.0.0", string runtime = "win-x64", bool dirty = false)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            Add("ServerPanel-2.0.0-win-x64/ServerPanel.App.exe", "MZ-test-new");
            Add("ServerPanel-2.0.0-win-x64/release.json", JsonSerializer.Serialize(new { version, runtime, tag = "v" + version, dirty }));
            if (extra is not null) Add(extra, "bad");
        }
        return stream.ToArray();
    }

    private static string Metadata(byte[] zip, string tag = "v2.0.0", bool draft = false, bool prerelease = false) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag,
            draft,
            prerelease,
            assets = new[] {
                new { name = Name, size = zip.Length, browser_download_url = Url + Name, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(zip)) },
                new { name = Name + ".sha256", size = 97, browser_download_url = Url + Name + ".sha256", digest = "" }
            }
        });

    private sealed class FakeHttp(string metadata, byte[] zip, string? checksum = null, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<(string Url, string? Authorization)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.ToString()));
            var uri = request.RequestUri.ToString();
            HttpContent content = uri.EndsWith("/latest", StringComparison.Ordinal) ? new StringContent(metadata) :
                uri.EndsWith(".sha256", StringComparison.Ordinal) ? new StringContent((checksum ?? Convert.ToHexString(SHA256.HashData(zip))) + "  " + Name + "\n") : new ByteArrayContent(zip);
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
