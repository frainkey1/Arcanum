using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

internal sealed record BrowserExtensionPackage(string Key, string Archive, string Sha256)
{
    public static readonly BrowserExtensionPackage DuckDuckGo = new("duckduckgo", "duckduckgo-2026.12.4.zip",
        "CAC225CE6D1F89F7E43AA49FD7D46D192B1C6D77DFA4D4BAA5C3702E3A8665F6");
    public static readonly BrowserExtensionPackage UBlock = new("ubol", "ubol-2026.1204.2038.zip",
        "D50802F5EBBCD4B3A7D346F1E062E000DB2BCF0557D9A314594383419D6038D4");

    public string GetArchive(string runtimeRoot) => Path.Combine(runtimeRoot, "extensions", Archive);

    public CoreWebView2BrowserExtension? FindInstalled(string packageRoot, IReadOnlyList<CoreWebView2BrowserExtension> extensions)
    {
        var receipt = Receipt(packageRoot);
        var id = File.Exists(receipt) ? File.ReadAllText(receipt) : null;
        return extensions.FirstOrDefault(extension => extension.Id == id);
    }

    public async Task InstallAsync(CoreWebView2Profile profile, string packageRoot, string runtimeRoot)
    {
        var target = await Task.Run(() => PreparePackage(packageRoot, runtimeRoot));
        var extension = await profile.AddBrowserExtensionAsync(target);
        // WebView2 keeps the source directory and derives the ID from its path for these packages.
        // Keep a receipt outside that directory so writing it does not change extension contents.
        try
        {
            var receipt = Receipt(packageRoot);
            var stagingReceipt = receipt + ".tmp";
            File.WriteAllText(stagingReceipt, extension.Id);
            File.Move(stagingReceipt, receipt, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await extension.RemoveAsync();
            throw;
        }
    }

    private string Receipt(string packageRoot) => Path.Combine(packageRoot, Key + ".id");

    private string PreparePackage(string packageRoot, string runtimeRoot)
    {
        using var archive = File.OpenRead(GetArchive(runtimeRoot));
        if (Convert.ToHexString(SHA256.HashData(archive)) != Sha256)
            throw new InvalidDataException("The bundled extension package failed its checksum.");

        var target = Path.Combine(packageRoot, Path.GetFileNameWithoutExtension(Archive));
        if (File.Exists(Path.Combine(target, "manifest.json")))
            return target;

        Directory.CreateDirectory(packageRoot);
        var staging = Path.Combine(packageRoot, $".install-{Guid.NewGuid():N}");
        try
        {
            archive.Position = 0;
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
            zip.ExtractToDirectory(staging);
            if (!File.Exists(Path.Combine(staging, "manifest.json")))
                throw new InvalidDataException("The extension package is missing its manifest.");
            Directory.Move(staging, target);
            return target;
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }
}
