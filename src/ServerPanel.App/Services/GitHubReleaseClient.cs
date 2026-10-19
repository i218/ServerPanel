using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerPanel.App.Services;

public sealed record PanelRelease(Version Version, string PackageName, Uri PackageUrl, Uri ChecksumUrl, string Digest);

/// <summary>Anonymous, stable-channel updates from the project's fixed public repository.</summary>
public sealed class GitHubReleaseClient(HttpClient http)
{
    public const string Repository = "https://github.com/i218/ServerPanel";
    private const long PackageLimit = 256 * 1024 * 1024;

    public async Task<PanelRelease?> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        var json = await ReadAsync(new Uri("https://api.github.com/repos/i218/ServerPanel/releases/latest"), 1024 * 1024, cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean() ||
            !Regex.IsMatch(tag, @"^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$"))
            throw new InvalidDataException("The latest release is not a stable version.");
        var version = Version.Parse(tag[1..]);
        if (version <= new Version(current.Major, current.Minor, Math.Max(0, current.Build))) return null;
        var name = $"ServerPanel-{version}-win-x64.zip";
        var assets = root.GetProperty("assets").EnumerateArray().ToArray();
        JsonElement Find(string assetName) => assets.Single(a => a.GetProperty("name").GetString() == assetName);
        var package = Find(name);
        var checksum = Find(name + ".sha256");
        if (package.GetProperty("size").GetInt64() is <= 0 or > PackageLimit || checksum.GetProperty("size").GetInt64() is <= 0 or > 1024)
            throw new InvalidDataException("Release asset size is outside the supported limits.");
        Uri AssetUrl(JsonElement asset, string assetName)
        {
            var expected = $"{Repository}/releases/download/{tag}/{assetName}";
            if (asset.GetProperty("browser_download_url").GetString() != expected)
                throw new InvalidDataException("Unexpected release download URL.");
            return new Uri(expected);
        }
        var digest = package.TryGetProperty("digest", out var value) ? value.GetString() ?? "" : "";
        if (!Regex.IsMatch(digest, "^sha256:[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("GitHub's SHA-256 asset digest is missing.");
        return new PanelRelease(version, name, AssetUrl(package, name), AssetUrl(checksum, name + ".sha256"), digest[7..]);
    }

    public async Task<string> PrepareAsync(PanelRelease release, string directory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var checksum = System.Text.Encoding.ASCII.GetString(await ReadAsync(release.ChecksumUrl, 1024, cancellationToken)).Trim();
        var match = Regex.Match(checksum, @"^([a-fA-F0-9]{64})  " + Regex.Escape(release.PackageName) + "$");
        if (!match.Success || !string.Equals(match.Groups[1].Value, release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Release checksums disagree.");
        var archivePath = Path.Combine(directory, "package.zip");
        await using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            await DownloadAsync(release.PackageUrl, output, PackageLimit, cancellationToken);
        await using (var input = File.OpenRead(archivePath))
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
            if (!actual.Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Downloaded package SHA-256 verification failed.");
        }
        return ExtractExecutable(archivePath, release.Version, directory);
    }

    public static string ExtractExecutable(string archivePath, Version version, string directory)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var prefix = $"ServerPanel-{version}-win-x64/";
        if (archive.Entries.Count > 2000) throw new InvalidDataException("Too many package entries.");
        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            total = checked(total + entry.Length);
            if (total > 1024L * 1024 * 1024 || !entry.FullName.StartsWith(prefix, StringComparison.Ordinal) ||
                entry.FullName.Contains('\\') || entry.FullName.Contains(':') ||
                entry.FullName.Split('/').Any(p => p is "." or "..") || !names.Add(entry.FullName) ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("Unsafe or oversized release archive.");
        }
        var manifest = archive.GetEntry(prefix + "release.json") ?? throw new InvalidDataException("Missing release manifest.");
        if (manifest.Length > 16384) throw new InvalidDataException("Oversized release manifest.");
        using (var stream = manifest.Open())
        using (var document = JsonDocument.Parse(stream))
        {
            var root = document.RootElement;
            if (root.GetProperty("version").GetString() != version.ToString() || root.GetProperty("runtime").GetString() != "win-x64" ||
                root.GetProperty("tag").GetString() != "v" + version || root.GetProperty("dirty").GetBoolean())
                throw new InvalidDataException("Release manifest does not match a clean Windows x64 release.");
        }
        var executable = archive.GetEntry(prefix + "ServerPanel.App.exe") ?? throw new InvalidDataException("Missing application executable.");
        if (executable.Length is < 2 or > PackageLimit) throw new InvalidDataException("Invalid executable size.");
        var target = Path.Combine(directory, "new.exe");
        executable.ExtractToFile(target, overwrite: false);
        using var pe = File.OpenRead(target);
        if (pe.ReadByte() != 'M' || pe.ReadByte() != 'Z') throw new InvalidDataException("Invalid Windows executable.");
        return target;
    }

    private async Task<byte[]> ReadAsync(Uri uri, long limit, CancellationToken cancellationToken)
    {
        using var result = new MemoryStream();
        await DownloadAsync(uri, result, limit, cancellationToken);
        return result.ToArray();
    }

    private async Task DownloadAsync(Uri uri, Stream output, long limit, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("ServerPanel-Updater/1.0");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Update response is too large.");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[81920];
        long length = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken)) != 0)
        {
            length += count;
            if (length > limit) throw new InvalidDataException("Update response is too large.");
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
    }
}
