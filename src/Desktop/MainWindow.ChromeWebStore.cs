using System.IO;
using System.Net.Http;
using System.Windows;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private string ChromeStoreDirectory => Path.Combine(BrowserPackageDirectory, "ChromeWebStore");
    private CancellationTokenSource? chromeStoreDownload;

    private void OpenChromeWebStore_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(ChatView);
        OpenBrowserTab(ChromeWebStore.Home, null);
    }

    private async Task InstallChromeStoreExtensionAsync(BrowserTabView tab, string id, string runtimeVersion)
    {
        if (closing || !tab.IsVisible || tab.ChromeStoreListingId != id)
            return;
        if (extensionOperation is not null)
        {
            tab.ShowStatus("Another browser extension operation is in progress.");
            return;
        }

        using var download = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        chromeStoreDownload = download;
        try
        {
            await RunExtensionOperationAsync(async profile =>
            {
                if ((await profile.GetBrowserExtensionsAsync()).Any(extension => extension.Id == id))
                {
                    tab.ShowStatus("This extension is already installed. Manage it under Extensions.");
                    return;
                }

                tab.ShowStatus("Downloading and verifying the Chrome Web Store extension…");
                var staging = Path.Combine(ChromeStoreDirectory, $".install-{id}-{Guid.NewGuid():N}");
                var target = Path.Combine(ChromeStoreDirectory, id);
                var moved = false;
                var installed = false;
                try
                {
                    var manifest = await DownloadChromeStoreManifestAsync(id, ChromeWebStore.PackageAddress(id, runtimeVersion),
                        staging, download.Token);

                    if (closing || !tab.IsVisible || tab.ChromeStoreListingId != id || !ConfirmBrowserExtension(manifest, fromChromeStore: true))
                    {
                        tab.ShowStatus("Extension installation canceled.");
                        return;
                    }

                    RemoveChromeStoreFolder(id);
                    Directory.Move(staging, target);
                    moved = true;
                    await InstallManagedBrowserExtensionAsync(profile, target, id);
                    installed = true;
                    tab.ShowStatus($"Installed {manifest.Name}. Reload open pages to apply it.");
                }
                catch (OperationCanceledException)
                {
                    tab.ShowStatus(closing ? "" : "The Chrome Web Store download timed out. Try again.");
                }
                catch (Exception error) when (IsExtensionError(error) || error is HttpRequestException)
                {
                    tab.ShowStatus($"Couldn’t install from the Chrome Web Store. {error.Message}");
                }
                finally
                {
                    if (!installed)
                        CleanChromeStoreStaging(moved ? target : staging);
                }
            });
        }
        finally { chromeStoreDownload = null; }
    }

    private void RemoveChromeStoreFolder(string id)
    {
        if (ChromeWebStore.IsExtensionId(id))
        {
            var path = Path.Combine(ChromeStoreDirectory, id);
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    private static void CleanChromeStoreStaging(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not remove browser extension staging ({0}).", error.GetType().Name);
        }
    }
}
