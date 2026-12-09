using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record RuntimePackUpdate(ComputeBackend Backend, string Release, string Build, long Bytes, string Sha256);

public sealed partial class RuntimePackManager
{
    private const string GithubReleaseApi = "https://api.github.com/repos/ggml-org/llama.cpp/releases/";
    private const string GithubDownload = "https://github.com/ggml-org/llama.cpp/releases/download/";
    private const long MaxRuntimeArchiveBytes = 512L * 1024 * 1024;

    public async Task<RuntimePackUpdate?> CheckForUpdateAsync(HttpClient client, ComputeBackend backend, CancellationToken token)
    {
        using var release = await ReadReleaseAsync(client, "latest", token).ConfigureAwait(false);
        var releaseTag = release.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!StableReleaseTag().IsMatch(releaseTag) && BuildNumber(releaseTag) is null)
            throw new InvalidDataException("The official runtime release has an unsupported version.");

        var build = releaseTag;
        if (BuildNumber(releaseTag) is null)
        {
            var (bytes, sha256) = ReadAsset(release.RootElement, "nightly-tag.txt", 48);
            using var pointer = new MemoryStream();
            await DownloadVerifiedAsync(client, GithubDownload + releaseTag + "/nightly-tag.txt",
                bytes, sha256, pointer, progress: null, token).ConfigureAwait(false);
            build = Encoding.UTF8.GetString(pointer.ToArray()).Trim();
        }

        var offeredBuild = BuildNumber(build) ?? throw new InvalidDataException("The official release has no valid Windows build tag.");
        var active = GetActivePack(backend);
        if (BuildNumber(active.Version) is { } activeBuild)
        {
            if (activeBuild > offeredBuild || activeBuild == offeredBuild && active.Installed)
                return null;
        }
        else if (active.Installed)
        {
            throw new InvalidOperationException("This custom runtime has no comparable official build number.");
        }

        var filename = RuntimeArchiveName(backend, build);
        using var buildRelease = await ReadReleaseAsync(client, "tags/" + build, token).ConfigureAwait(false);
        if (buildRelease.RootElement.GetProperty("tag_name").GetString() != build)
            throw new InvalidDataException("GitHub returned a different build than the stable release specifies.");
        var (size, hash) = ReadAsset(buildRelease.RootElement, filename, MaxRuntimeArchiveBytes);
        return new RuntimePackUpdate(backend, releaseTag, build, size, hash);
    }

    public async Task<RuntimePackInfo> DownloadUpdateAsync(HttpClient client, RuntimePackUpdate update, CancellationToken token,
        IProgress<double>? progress = null)
    {
        if (BuildNumber(update.Build) is null || update.Bytes is <= 0 or > MaxRuntimeArchiveBytes ||
            update.Sha256.Length != 64 || !update.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("The runtime update does not have a valid build and SHA-256 hash.");

        var url = GithubDownload + update.Build + "/" + RuntimeArchiveName(update.Backend, update.Build);
        var origin = $"{url}#sha256={update.Sha256.ToLowerInvariant()}";
        var existing = List().FirstOrDefault(pack => pack.Backend == update.Backend && pack.Origin == origin && pack.Installed);
        if (existing is not null)
        {
            await VerifyAsync(existing.Id, token).ConfigureAwait(false);
            return List().Single(pack => pack.Id == existing.Id);
        }

        Directory.CreateDirectory(storageRoot);
        EnsureOrdinaryEntry(storageRoot, directory: true);
        var staging = Path.Combine(storageRoot, $".download-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var download = Path.Combine(staging, "runtime.zip");
            await using (var output = new FileStream(download, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
            {
                await DownloadVerifiedAsync(client, url, update.Bytes, update.Sha256, output, progress, token)
                    .ConfigureAwait(false);
            }

            var files = await ExtractRuntimeFilesAsync(download, staging, token).ConfigureAwait(false);
            var manifest = new PackManifest(1, update.Build, update.Backend, "win-x64", origin,
                $"Official llama.cpp Windows {BackendFolder(update.Backend)} build.", files);
            var manifestPath = Path.Combine(staging, ManifestName);
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, Json), token).ConfigureAwait(false);
            return await ImportAsync(manifestPath, token).ConfigureAwait(false);
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    public static bool IsUpdateDue(DateTimeOffset? lastCheck, DateTimeOffset now, bool monthly) =>
        lastCheck is null || now >= (monthly ? lastCheck.Value.AddMonths(1) : lastCheck.Value.AddDays(7));

    private static async Task<PackFile[]> ExtractRuntimeFilesAsync(string download, string staging, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(download);
        var files = new List<PackFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[65536];
        long size = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.Name;
            if (!name.Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase) &&
                !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!FileNamePattern().IsMatch(name) || ReservedNamePattern().IsMatch(name) || !names.Add(name) ||
                files.Count == 512 || entry.Length > 1024L * 1024 * 1024 - size)
                throw new InvalidDataException("The official runtime ZIP contains an invalid or oversized payload.");
            size += entry.Length;
            var path = Path.Combine(staging, name);
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous))
            await using (var input = entry.Open())
            {
                var remaining = entry.Length;
                for (int count; (count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0;)
                {
                    remaining -= count;
                    if (remaining < 0)
                        throw new InvalidDataException($"The expanded runtime file exceeds its declared size: {name}.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                if (remaining != 0)
                    throw new InvalidDataException($"The expanded runtime file is incomplete: {name}.");
            }
            await using var payload = OpenRead(path);
            files.Add(new PackFile(name, Convert.ToHexString(await SHA256.HashDataAsync(payload, token).ConfigureAwait(false))));
        }
        return files.ToArray();
    }

    private static async Task<JsonDocument> ReadReleaseAsync(HttpClient client, string path, CancellationToken token)
    {
        using var request = NewGithubRequest(GithubReleaseApi + path);
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    private static (long Size, string Hash) ReadAsset(JsonElement release, string name, long limit)
    {
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
                continue;
            var size = asset.GetProperty("size").GetInt64();
            var digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            if (size > 0 && size <= limit && digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
                digest[7..].All(Uri.IsHexDigit))
                return (size, digest[7..]);
            break;
        }
        throw new InvalidDataException($"The official release does not contain a verifiable {name}.");
    }

    private static async Task DownloadVerifiedAsync(HttpClient client, string url, long size, string sha256, Stream target,
        IProgress<double>? progress, CancellationToken token)
    {
        using var request = NewGithubRequest(url);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long copied = 0;
        var percentage = -1;
        for (int count; (count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0;)
        {
            copied += count;
            if (copied > size)
                throw new InvalidDataException("The runtime download exceeded its published size.");
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            var next = (int)(copied * 100 / size);
            if (next != percentage)
            {
                percentage = next;
                progress?.Report(next / 100d);
            }
        }
        if (copied != size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The runtime download did not match the published SHA-256 and size.");
    }

    private static HttpRequestMessage NewGithubRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Arcanum/1.0");
        return request;
    }

    private static string RuntimeArchiveName(ComputeBackend backend, string build) =>
        $"llama-{build}-bin-win-{BackendFolder(backend)}-x64.zip";

    private static int? BuildNumber(string? tag) =>
        tag is not null && RuntimeBuildTag().IsMatch(tag) && int.TryParse(tag.AsSpan(1), out var build) ? build : null;

    [GeneratedRegex(@"^b[0-9]{1,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex RuntimeBuildTag();

    [GeneratedRegex(@"^v[0-9]{1,8}\.[0-9]{1,8}\.[0-9]{1,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex StableReleaseTag();
}
