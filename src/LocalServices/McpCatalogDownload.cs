using System.Buffers;
using System.Security.Cryptography;

namespace Arcanum.LocalServices;

internal static class McpCatalogDownload
{
    private const long MaximumBundleBytes = 256L * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromMinutes(4)
    };

    internal static async Task SaveAsync(McpOneClickEntry entry, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken, HttpClient? client = null)
    {
        var url = entry.Url;
        var extension = entry.Recipe?.Kind == "windows-zip" ? ".zip" : ".mcpb";
        if (url is null || !AllowedHost(url) || url.Host != "github.com" || entry.Sha256 is null ||
            !url.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
            !url.AbsolutePath.Contains("/releases/download/", StringComparison.Ordinal))
            throw new InvalidDataException("The catalog has an invalid download for this plugin.");
        await SavePinnedAsync(new(url, entry.Sha256), destination, progress, cancellationToken, client).ConfigureAwait(false);
    }

    internal static async Task SavePinnedAsync(McpCatalogArtifact artifact, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken, HttpClient? client = null)
    {
        var (url, hash, _) = artifact;
        if (!AllowedHost(url) || hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The catalog dependency has an invalid URL or checksum.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        try
        {
            using var initial = await (client ?? Client).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if ((int)initial.StatusCode is >= 300 and < 400 && initial.Headers.Location is { } location)
            {
                var resolved = new Uri(url, location);
                if (!AllowedHost(resolved) || !(resolved.Host == url.Host || url.Host == "github.com" &&
                    resolved.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("The plugin download redirected to an unsupported host.");
                using var redirected = await (client ?? Client).GetAsync(resolved, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                await CopyAsync(redirected, destination, hash, progress, token).ConfigureAwait(false);
                return;
            }
            await CopyAsync(initial, destination, hash, progress, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The plugin download timed out. Try installing it again.");
        }
    }

    private static async Task CopyAsync(HttpResponseMessage response, string destination, string expectedHash,
        IProgress<int>? progress, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length > MaximumBundleBytes)
            throw new InvalidDataException("The plugin bundle exceeds 256 MB.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, useAsync: true);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        long copied = 0;
        var lastPercent = -1;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                copied += count;
                if (copied > MaximumBundleBytes)
                    throw new InvalidDataException("The plugin bundle exceeds 256 MB.");
                hash.AppendData(buffer.AsSpan(0, count));
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                var percent = length is > 0 ? (int)Math.Min(99, copied * 100 / length.Value) : 0;
                if (percent != lastPercent)
                    progress?.Report(lastPercent = percent);
            }
            if (length is not null && length != copied || !Convert.ToHexString(hash.GetHashAndReset())
                    .Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded plugin did not match its catalog checksum.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool AllowedHost(Uri url) => url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort && url.UserInfo.Length == 0 &&
        url.Host is "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or
            "nodejs.org" or "www.python.org" or "registry.npmjs.org" or "files.pythonhosted.org";
}
