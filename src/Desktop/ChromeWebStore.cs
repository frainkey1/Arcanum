using System.IO;
using System.IO.Compression;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Arcanum.Desktop;

internal static class ChromeWebStore
{
    internal static readonly Uri Home = new("https://chromewebstore.google.com/");
    private const long MaxExtractedBytes = 256L * 1024 * 1024;
    private const int MaxEntries = 10_000;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    internal sealed record Update(Version Version, Uri Package);

    internal static string? ListingId(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 || url.IdnHost != Home.Host)
            return null;
        var segments = url.AbsolutePath.TrimEnd('/').Split('/');
        return segments.Length is 3 or 4 && segments[1] == "detail" && IsExtensionId(segments[^1]) ? segments[^1] : null;
    }

    internal static bool IsExtensionId(string id) => id.Length == 32 && id.All(c => c is >= 'a' and <= 'p');

    internal static bool IsPackageSource(Uri uri) => uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.IdnHost is "clients2.google.com" or "clients2.googleusercontent.com" or "chromewebstore.google.com" ||
            uri.IdnHost.EndsWith(".gvt1.com", StringComparison.Ordinal));

    internal static Uri PackageAddress(string id, string runtimeVersion) => UpdateServiceAddress(
        id, runtimeVersion, "redirect", $"id={id}&installsource=ondemand&uc");

    private static Uri UpdateServiceAddress(string id, string runtimeVersion, string response, string request)
    {
        if (!IsExtensionId(id))
            throw new ArgumentException("The Chrome Web Store extension ID is invalid.", nameof(id));
        if (!Version.TryParse(runtimeVersion.Split(' ')[0], out var version))
            throw new InvalidDataException("The browser runtime did not report its version.");
        var query = Uri.EscapeDataString(request);
        return new($"https://clients2.google.com/service/update2/crx?response={response}&prod=chromecrx&prodchannel=stable&prodversion={version}&acceptformat=crx3&x={query}");
    }

    internal static Version ParseExtensionVersion(string? value)
    {
        var parts = value?.Split('.') ?? [];
        var numbers = new ushort[4];
        if (parts.Length is < 1 or > 4 || !parts.All(part => part.Length is >= 1 and <= 5 &&
            (part.Length == 1 || part[0] != '0') && part.All(char.IsAsciiDigit)))
            throw new InvalidDataException("The extension has an invalid version.");
        for (var index = 0; index < parts.Length; index++)
            if (!ushort.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[index]))
                throw new InvalidDataException("The extension has an invalid version.");
        return new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    internal static async Task<Update?> CheckUpdateAsync(string id, string runtimeVersion, Version installed, CancellationToken token)
    {
        var address = UpdateServiceAddress(id, runtimeVersion, "updatecheck", $"id={id}&v={installed}&uc");
        using var response = await Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(64 * 1024, token).ConfigureAwait(false);
        return ParseUpdate(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), id, installed);
    }

    internal static Update? ParseUpdate(string xml, string id, Version installed)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 64 * 1024 });
            XNamespace ns = "http://www.google.com/update2/response";
            var root = XDocument.Load(reader).Root;
            var item = root?.Elements(ns + "app").FirstOrDefault(app => (string?)app.Attribute("appid") == id);
            var check = item?.Element(ns + "updatecheck");
            if ((string?)check?.Attribute("status") == "noupdate")
                return null;
            if ((string?)item?.Attribute("status") != "ok" || (string?)check?.Attribute("status") != "ok")
                throw new InvalidDataException("The Chrome Web Store did not return a valid update response.");

            var version = ParseExtensionVersion((string?)check!.Attribute("version"));
            if (version <= installed)
                return null;
            if (!Uri.TryCreate((string?)check.Attribute("codebase"), UriKind.Absolute, out var address) || !IsPackageSource(address))
                throw new InvalidDataException("The Chrome Web Store returned an unexpected update download server.");
            return new Update(version, address);
        }
        catch (XmlException error)
        {
            throw new InvalidDataException("The Chrome Web Store returned invalid update metadata.", error);
        }
    }

    internal static async Task<MemoryStream> DownloadAsync(Uri address, CancellationToken token)
    {
        if (!IsPackageSource(address))
            throw new InvalidDataException("The package is outside the Chrome Web Store download service.");
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            using var response = await Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(address, location, out var next) || !IsPackageSource(next))
                    throw new InvalidDataException("The Chrome Web Store redirected to an unexpected download server.");
                address = next;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > ChromeStorePackage.MaximumDownloadBytes)
                throw new InvalidDataException("The extension package is too large.");
            using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var package = new MemoryStream();
            try
            {
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (package.Length + read > ChromeStorePackage.MaximumDownloadBytes)
                        throw new InvalidDataException("The extension package is too large.");
                    package.Write(buffer, 0, read);
                }
                package.Position = 0;
                return package;
            }
            catch
            {
                package.Dispose();
                throw;
            }
        }
        throw new InvalidDataException("The extension download redirected too many times.");
    }

    internal static void ExtractVerifiedPackage(byte[] zip, string publicKey, string staging, CancellationToken token)
    {
        using var archive = new ZipArchive(new MemoryStream(zip, writable: false), ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries)
            throw new InvalidDataException("The extension package contains too many files.");

        long extracted = 0;
        var buffer = new byte[64 * 1024];
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var parts = entry.FullName.TrimEnd('/').Split('/');
            if (parts.Any(part => !IsFileName(part)) || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("The extension package contains an invalid file path.");
            // Chrome's store-generated metadata is unnecessary for an unpacked install.
            if (parts[0].Equals("_metadata", StringComparison.OrdinalIgnoreCase))
                continue;
            var target = Path.Combine(staging, Path.Combine(parts));
            if (entry.Name.Length == 0)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = entry.Open();
            using var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
            int read;
            while ((read = source.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                extracted += read;
                if (extracted > MaxExtractedBytes)
                    throw new InvalidDataException("The unpacked extension is too large.");
                destination.Write(buffer, 0, read);
            }
        }

        BrowserExtensionManifest.Read(staging);
        var manifest = Path.Combine(staging, "manifest.json");
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            // Give WebView2 the verified developer key so the unpacked ID stays tied to the listing.
            json["key"] = publicKey;
            File.WriteAllText(manifest, json.ToJsonString());
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The extension manifest is not valid JSON.", error);
        }
    }

    private static bool IsFileName(string name) => name.Length > 0 && !name.EndsWith('.') && !name.EndsWith(' ') &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !Regex.IsMatch(name.Split('.')[0].TrimEnd(), @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[0-9¹²³])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
