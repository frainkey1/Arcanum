using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Arcanum.Desktop;

internal static class AppUpdateChecks
{
    internal static async Task RunAsync(string directory)
    {
        var handler = new ReleaseHandler();
        using var testClient = new HttpClient(handler);
        if (await MainWindow.ReadLatestAppReleaseAsync(testClient, CancellationToken.None) is not null)
            throw new InvalidOperationException("An empty GitHub Releases page must report no published release.");

        handler.Status = HttpStatusCode.OK;
        var checksum = new string('a', 64);
        handler.Payload = JsonSerializer.Serialize(new
        {
            tag_name = "v1.10.0",
            assets = new[] { new { name = AppUpdateInstaller.AssetName, size = 1024, digest = "sha256:" + checksum } }
        });
        var release = await MainWindow.ReadLatestAppReleaseAsync(testClient, CancellationToken.None);
        var tag = release?.Tag;
        if (tag != "v1.10.0" || MainWindow.CompareAppRelease(tag, "1.9.0") is not > 0 ||
            MainWindow.CompareAppRelease(tag, "1.10.0") != 0 ||
            MainWindow.CompareAppRelease(tag, "1.10.0-dev") is not > 0 ||
            MainWindow.CompareAppRelease(tag, "2.0.0") is not < 0 ||
            MainWindow.CompareAppRelease("december-release", "2.0.0") is not null)
            throw new InvalidOperationException("App updates must compare release and installed versions numerically.");
        if (release?.Package is not { Bytes: 1024 } package || package.Sha256 != checksum ||
            !package.Url.EndsWith("/v1.10.0/" + AppUpdateInstaller.AssetName, StringComparison.Ordinal))
            throw new InvalidOperationException("An installable release must supply an official asset and SHA-256 digest.");

        handler.Payload = """{"tag_name":"v1.10.0","assets":[{"name":"Arcanum-win-x64-app.zip","size":1024}]}""";
        if (await MainWindow.ReadLatestAppReleaseAsync(testClient, CancellationToken.None) is not { Package: null })
            throw new InvalidOperationException("Releases without an asset digest must remain viewable without enabling installation.");

        handler.Payload = "{}";
        try
        {
            await MainWindow.ReadLatestAppReleaseAsync(testClient, CancellationToken.None);
            throw new InvalidOperationException("An invalid release payload should report a check failure.");
        }
        catch (JsonException) { }

        CheckInstallation(directory, grouped: false);
        CheckInstallation(directory, grouped: true);
        Console.WriteLine("App update checks passed for release metadata, safe extraction, replacement and rollback.");
    }

    private static void CheckInstallation(string root, bool grouped)
    {
        var directory = Path.Combine(root, grouped ? "app-update-grouped" : "app-update-flat");
        var installation = Path.Combine(directory, "current");
        var payload = Path.Combine(directory, "payload");
        Directory.CreateDirectory(installation);
        Directory.CreateDirectory(Path.Combine(installation, "runtime"));
        File.WriteAllText(Path.Combine(installation, "runtime", "model.gguf"), "preserve");
        File.WriteAllText(Path.Combine(installation, "preferences.json"), "preserve");
        File.WriteAllText(Path.Combine(installation, "Arcanum.exe"), "before");

        var archivePath = Path.Combine(directory, AppUpdateInstaller.AssetName);
        var appFiles = new[] { "Arcanum.dll", "Arcanum.deps.json", "Arcanum.runtimeconfig.json",
            "hostfxr.dll", "hostpolicy.dll" }.Select(name => grouped ? "app/" + name : name)
            .Prepend("Arcanum.exe").ToArray();
        if (grouped)
        {
            Directory.CreateDirectory(Path.Combine(installation, "app"));
            File.WriteAllText(Path.Combine(installation, "app", "Arcanum.dll"), "before");
        }
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            foreach (var name in appFiles)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write("updated");
            }
        }

        AppUpdateInstaller.Extract(archivePath, payload, CancellationToken.None);
        AppUpdateInstaller.ReplaceAppFiles(payload, installation);
        if (File.ReadAllText(Path.Combine(installation, "Arcanum.exe")) != "updated" ||
            File.ReadAllText(Path.Combine(installation, "runtime", "model.gguf")) != "preserve" ||
            File.ReadAllText(Path.Combine(installation, "preferences.json")) != "preserve")
            throw new InvalidOperationException("Installing an app update must preserve the runtime and user data.");

        foreach (var name in appFiles)
            File.WriteAllText(Path.Combine(payload, name), "failed replacement");
        using (File.Open(Path.Combine(installation, "Arcanum.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                AppUpdateInstaller.ReplaceAppFiles(payload, installation);
                throw new InvalidOperationException("A locked executable must prevent successful installation.");
            }
            catch (IOException) { }
        }
        if (appFiles.Any(name => File.ReadAllText(Path.Combine(installation, name)) != "updated"))
            throw new InvalidOperationException("A failed update must restore files it already replaced.");

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
            archive.CreateEntry("../outside.dll");
        try
        {
            AppUpdateInstaller.Extract(archivePath, Path.Combine(directory, "invalid"), CancellationToken.None);
            throw new InvalidOperationException("An update ZIP must reject paths outside the app folder.");
        }
        catch (InvalidDataException) { }
    }

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.NotFound;
        internal string Payload { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/frainkey1/Arcanum/releases/latest" ||
                !request.Headers.UserAgent.Any())
                throw new InvalidOperationException("The update check must use Arcanum’s GitHub release endpoint.");
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Payload) });
        }
    }
}
