using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static readonly TimeSpan ChromeStoreUpdateInterval = TimeSpan.FromHours(6);
    private readonly Dictionary<string, Version> chromeStoreNeedsConsent = new(StringComparer.Ordinal);
    private DispatcherTimer? chromeStoreUpdateTimer;
    private sealed record ChromeStoreReplacement(string PreviousFolder, string NewFolder);

    private void StartChromeStoreUpdates()
    {
        chromeStoreUpdateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        chromeStoreUpdateTimer.Tick += async (_, _) =>
        {
            if (closing || extensionOperation is not null || extensionOptionsDialog is not null)
                return;
            chromeStoreUpdateTimer.Interval = ChromeStoreUpdateInterval;
            await CheckChromeStoreUpdatesAsync(manual: false);
        };
        chromeStoreUpdateTimer.Start();
    }

    private async void CheckChromeStoreUpdates_Click(object sender, RoutedEventArgs e) =>
        await CheckChromeStoreUpdatesAsync(manual: true);

    internal async Task CheckChromeStoreUpdatesAsync(bool manual)
    {
        if (closing || extensionOperation is not null || extensionOptionsDialog is not null)
            return;
        try
        {
            if (!manual && (!Directory.Exists(BrowserExtensionReceipts) ||
                    !Directory.EnumerateFiles(BrowserExtensionReceipts).Any(path =>
                        ReadChromeStorePath(Path.GetFileName(path)) is not null)))
                return;
        }
        catch (Exception error) when (IsExtensionError(error))
        {
            System.Diagnostics.Trace.TraceWarning("Could not list Chrome Store updates ({0}).", error.GetType().Name);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        chromeStoreDownload = cancellation;
        var updated = 0;
        var consentNeeded = 0;
        var failed = 0;
        var enabled = 0;
        var disabled = 0;
        try
        {
            await RunExtensionOperationAsync(async profile =>
            {
                var runtime = (await GetBrowserEnvironmentAsync()).BrowserVersionString;
                foreach (var extension in await profile.GetBrowserExtensionsAsync())
                {
                    if (cancellation.IsCancellationRequested)
                        break;

                    var oldPath = ReadChromeStorePath(extension.Id);
                    if (oldPath is null)
                        continue;
                    if (!extension.IsEnabled)
                    {
                        disabled++;
                        continue;
                    }

                    enabled++;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    try
                    {
                        var previous = BrowserExtensionManifest.Read(oldPath);
                        var update = await ChromeWebStore.CheckUpdateAsync(extension.Id, runtime, previous.Version, timeout.Token);
                        if (update is null)
                        {
                            chromeStoreNeedsConsent.Remove(extension.Id);
                            continue;
                        }
                        if (!manual && chromeStoreNeedsConsent.TryGetValue(extension.Id, out var pendingVersion) &&
                            pendingVersion == update.Version)
                        {
                            consentNeeded++;
                            continue;
                        }
                        var name = $"{extension.Id}-{Guid.NewGuid():N}";
                        var candidate = Path.Combine(ChromeStoreDirectory, name);
                        try
                        {
                            var manifest = await DownloadChromeStoreManifestAsync(extension.Id, update.Package, candidate, timeout.Token);
                            if (manifest.Version != update.Version)
                                throw new InvalidDataException("The signed update has a different version from the store listing.");
                            if (closing)
                                break;
                            if (manifest.ExpandsAccess(previous) &&
                                (!manual || !ConfirmBrowserExtension(manifest, fromChromeStore: true, updating: true)))
                            {
                                chromeStoreNeedsConsent[extension.Id] = manifest.Version;
                                consentNeeded++;
                                continue;
                            }
                            await ReplaceChromeStoreExtensionAsync(profile, extension.Id, Path.GetFileName(oldPath), name);
                            chromeStoreNeedsConsent.Remove(extension.Id);
                            updated++;
                        }
                        finally
                        {
                            if (!File.Exists(ChromeStoreJournalPath(extension.Id)) && ReadChromeStorePath(extension.Id) != candidate)
                                CleanChromeStoreStaging(candidate);
                        }
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                    catch (Exception error) when (IsExtensionError(error) || error is HttpRequestException or OperationCanceledException)
                    {
                        failed++;
                        System.Diagnostics.Trace.TraceWarning("Chrome Store update failed ({0}).", error.GetType().Name);
                    }
                }
            }, () =>
            {
                var results = new List<string>();
                if (updated != 0)
                    results.Add($"Updated {updated} {(updated == 1 ? "extension" : "extensions")}. Reload open pages to apply changes.");
                if (consentNeeded != 0)
                    results.Add($"{consentNeeded} {(consentNeeded == 1 ? "update needs" : "updates need")} approval for new permissions.");
                if (failed != 0)
                    results.Add($"{failed} {(failed == 1 ? "extension" : "extensions")} couldn’t be checked or updated.");
                if (results.Count == 0 && manual)
                    results.Add(enabled != 0 ? "Enabled Chrome Web Store extensions are up to date." :
                        disabled == 0 ? "No Chrome Web Store extensions are installed." : "Enable a Chrome Web Store extension to update it.");
                return string.Join(" ", results);
            });
        }
        finally { chromeStoreDownload = null; }
    }

    private static async Task<BrowserExtensionManifest> DownloadChromeStoreManifestAsync(
        string id, Uri source, string folder, CancellationToken token)
    {
        using var package = await ChromeWebStore.DownloadAsync(source, token);
        return await Task.Run(() =>
        {
            var verified = ChromeStorePackage.Verify(package, id);
            ChromeWebStore.ExtractVerifiedPackage(verified.Zip, verified.PublicKey, folder, token);
            return BrowserExtensionManifest.Read(folder);
        }, token);
    }

    private string ChromeStoreJournalPath(string id) => Path.Combine(ChromeStoreDirectory, $".update-{id}.json");

    private string? ReadChromeStorePath(string id)
    {
        if (!ChromeWebStore.IsExtensionId(id))
            return null;
        var receipt = Path.Combine(BrowserExtensionReceipts, id);
        return File.Exists(receipt) ? ChromeStorePath(id, File.ReadAllText(receipt)) : null;
    }

    private string? ChromeStorePath(string id, string? folder) => ChromeWebStore.IsExtensionId(id) &&
        (folder == id || folder is { Length: 65 } && folder.StartsWith(id + "-", StringComparison.Ordinal) &&
            Guid.TryParseExact(folder[33..], "N", out _))
        ? Path.Combine(ChromeStoreDirectory, folder!) : null;

    private async Task ReplaceChromeStoreExtensionAsync(CoreWebView2Profile profile, string id, string previousFolder, string newFolder)
    {
        var journal = ChromeStoreJournalPath(id);
        WriteChromeStoreState(journal, JsonSerializer.Serialize(new ChromeStoreReplacement(previousFolder, newFolder)));
        try
        {
            var extension = await profile.AddBrowserExtensionAsync(ChromeStorePath(id, newFolder)!);
            if (extension.Id != id)
            {
                await extension.RemoveAsync();
                throw new InvalidDataException("WebView2 returned a different extension ID for the update.");
            }
            // WebView2 retains the unpacked path. Commit it only after successful registration.
            WriteChromeStoreState(Path.Combine(BrowserExtensionReceipts, id), newFolder);
        }
        finally { await RecoverChromeStoreReplacementAsync(profile, id); }
    }

    private async Task RecoverChromeStoreReplacementsAsync(CoreWebView2Profile profile)
    {
        if (!Directory.Exists(ChromeStoreDirectory))
            return;
        foreach (var journal in Directory.EnumerateFiles(ChromeStoreDirectory, ".update-*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(journal)[8..];
            if (ChromeWebStore.IsExtensionId(id))
                await RecoverChromeStoreReplacementAsync(profile, id);
        }
    }

    private async Task RecoverChromeStoreReplacementAsync(CoreWebView2Profile profile, string id)
    {
        var journal = ChromeStoreJournalPath(id);
        ChromeStoreReplacement? replacement;
        try { replacement = JsonSerializer.Deserialize<ChromeStoreReplacement>(File.ReadAllText(journal)); }
        catch (JsonException error) { throw new InvalidDataException("The extension update record is invalid.", error); }
        if (replacement is null || ChromeStorePath(id, replacement.PreviousFolder) is not { } previous ||
            ChromeStorePath(id, replacement.NewFolder) is not { } next || previous == next)
            throw new InvalidDataException("The extension update record contains an invalid location.");
        if (ReadChromeStorePath(id) == next)
            CleanChromeStoreStaging(previous);
        else
        {
            var restored = await profile.AddBrowserExtensionAsync(previous);
            if (restored.Id != id)
            {
                await restored.RemoveAsync();
                throw new InvalidDataException("The previous extension could not be restored.");
            }
            CleanChromeStoreStaging(next);
        }
        File.Delete(journal);
    }

    private static void WriteChromeStoreState(string path, string value)
    {
        var pending = path + ".tmp";
        File.WriteAllText(pending, value);
        File.Move(pending, path, overwrite: true);
    }
}
