using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private Task<CoreWebView2Environment>? browserEnvironment;
    private Task? extensionOperation;

    private string BrowserProfileDirectory =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(preferencesFile))!, "Browser");

    private string BrowserPackageDirectory =>
        Path.Combine(Path.GetDirectoryName(BrowserProfileDirectory)!, "BrowserExtensions");

    private async Task<CoreWebView2Environment> GetBrowserEnvironmentAsync()
    {
        try
        {
            return await (browserEnvironment ??= CoreWebView2Environment.CreateAsync(
                userDataFolder: BrowserProfileDirectory,
                options: new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = true }));
        }
        catch
        {
            browserEnvironment = null;
            throw;
        }
    }

    private async void BrowserSettings_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(BrowserSettingsView);
        RefreshBrowserAccessControls();
        await RunExtensionOperationAsync();
    }

    private void RefreshBrowserAccessControls()
    {
        AllowModelBrowserOption.IsChecked = desktopPreferences.AllowModelBrowser;
        UseBrowserSiteToolsOption.IsChecked = desktopPreferences.UseBrowserSiteTools;
        UseBrowserSiteToolsOption.IsEnabled = desktopPreferences.AllowModelBrowser;
        BrowserDevToolsOption.IsChecked = desktopPreferences.BrowserDevTools;
        BrowserSearchPredictionsOption.IsChecked = desktopPreferences.BrowserSearchPredictions;
        BrowserSearchSuggestions.SetIsEnabled(this, desktopPreferences.BrowserSearchPredictions);
    }

    private void BrowserAccess_Click(object sender, RoutedEventArgs e)
    {
        var previous = desktopPreferences;
        desktopPreferences = previous with
        {
            AllowModelBrowser = AllowModelBrowserOption.IsChecked == true,
            UseBrowserSiteTools = UseBrowserSiteToolsOption.IsChecked == true,
            BrowserDevTools = BrowserDevToolsOption.IsChecked == true,
            BrowserSearchPredictions = BrowserSearchPredictionsOption.IsChecked == true
        };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            BrowserDataStatus.Text = "Browser settings couldn't be saved.";
        }
        else
        {
            BrowserDataStatus.Text = "";
            foreach (var tab in WorkspacePages.Children.OfType<BrowserTabView>())
                tab.SetAccess(desktopPreferences.AllowModelBrowser, desktopPreferences.BrowserDevTools);
        }
        RefreshBrowserAccessControls();
    }

    private async Task<CoreWebView2Profile> ReadBrowserProfileAsync()
    {
        if (ExtensionProfileView.CoreWebView2 is null)
        {
            await ExtensionProfileView.EnsureCoreWebView2Async(await GetBrowserEnvironmentAsync());
            if (ExtensionProfileView.CoreWebView2 is { } browser)
            {
                browser.Settings.AreHostObjectsAllowed = false;
                browser.Settings.IsWebMessageEnabled = false;
                browser.Settings.AreDevToolsEnabled = false;
                browser.NewWindowRequested += (_, args) => args.Handled = true;
            }
        }
        return ExtensionProfileView.CoreWebView2?.Profile
            ?? throw new InvalidOperationException("The browser profile did not start.");
    }

    private async void BrowserDownloads_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var profile = await ReadBrowserProfileAsync();
            var path = Directory.CreateDirectory(profile.DefaultDownloadFolderPath).FullName;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            BrowserDataStatus.Text = path;
        }
        catch (Exception error) when (IsExtensionError(error) || error is System.ComponentModel.Win32Exception or WebView2RuntimeNotFoundException)
        {
            BrowserDataStatus.Text = "Couldn't open the browser downloads folder.";
        }
    }

    private async void ClearBrowserData_Click(object sender, RoutedEventArgs e)
    {
        var kinds = (ClearBrowserHistoryOption.IsChecked == true ? CoreWebView2BrowsingDataKinds.BrowsingHistory : 0) |
            (ClearBrowserCacheOption.IsChecked == true ? CoreWebView2BrowsingDataKinds.DiskCache : 0) |
            (ClearBrowserCookiesOption.IsChecked == true ? CoreWebView2BrowsingDataKinds.Cookies : 0);
        if (kinds == 0)
        {
            BrowserDataStatus.Text = "Select history, cache, or cookies.";
            return;
        }
        var confirmation = kinds.HasFlag(CoreWebView2BrowsingDataKinds.Cookies)
            ? "Clear the selected Arcanum browser data? Clearing cookies can sign you out of websites."
            : "Clear the selected Arcanum browser data?";
        if (MessagePrompt.Show(this, confirmation, "Clear browser data", MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        ClearBrowserDataButton.IsEnabled = false;
        try
        {
            var profile = await ReadBrowserProfileAsync();
            await profile.ClearBrowsingDataAsync(kinds);
            BrowserDataStatus.Text = "Selected browsing data cleared.";
        }
        catch (Exception error) when (IsExtensionError(error) || error is WebView2RuntimeNotFoundException)
        {
            BrowserDataStatus.Text = "Couldn't clear the selected browser data.";
        }
        finally
        {
            ClearBrowserDataButton.IsEnabled = true;
        }
    }

    private async void ExtensionAction_Click(object sender, RoutedEventArgs e) =>
        await RunExtensionOperationAsync(SelectedPackage(sender));

    private async void ExtensionRemove_Click(object sender, RoutedEventArgs e) =>
        await RunExtensionOperationAsync(SelectedPackage(sender), remove: true);

    private static BrowserExtensionPackage SelectedPackage(object sender) =>
        ((Button)sender).Tag as string == BrowserExtensionPackage.DuckDuckGo.Key
            ? BrowserExtensionPackage.DuckDuckGo
            : BrowserExtensionPackage.UBlock;

    private async Task RunExtensionOperationAsync(BrowserExtensionPackage? package = null, bool remove = false)
    {
        if (extensionOperation is not null || closing)
            return;
        extensionOperation = UpdateBrowserExtensionsAsync(package, remove);
        try { await extensionOperation; }
        finally { extensionOperation = null; }
    }

    private async Task UpdateBrowserExtensionsAsync(BrowserExtensionPackage? package, bool remove)
    {
        DuckDuckGoExtensionAction.IsEnabled = UBlockExtensionAction.IsEnabled = false;
        DuckDuckGoExtensionRemove.IsEnabled = UBlockExtensionRemove.IsEnabled = false;
        ExtensionOperationStatus.Text = package is null ? "Checking extensions…" : "Updating extension…";
        string? errorMessage = null;
        try
        {
            var profile = await ReadBrowserProfileAsync();
            if (package is not null)
            {
                try
                {
                    var extension = package.FindInstalled(BrowserPackageDirectory, await profile.GetBrowserExtensionsAsync());
                    if (remove)
                    {
                        if (extension is not null)
                            await extension.RemoveAsync();
                    }
                    else if (extension is null)
                        await package.InstallAsync(profile, BrowserPackageDirectory, runtimeRoot);
                    else
                        await extension.EnableAsync(!extension.IsEnabled);
                }
                catch (Exception error) when (IsExtensionError(error))
                {
                    errorMessage = $"Couldn’t update the extension. {error.Message}";
                }
            }

            var extensions = await profile.GetBrowserExtensionsAsync();
            UpdateExtensionRow(BrowserExtensionPackage.DuckDuckGo, extensions, DuckDuckGoExtensionStatus,
                DuckDuckGoExtensionAction, DuckDuckGoExtensionRemove, "DuckDuckGo");
            UpdateExtensionRow(BrowserExtensionPackage.UBlock, extensions, UBlockExtensionStatus,
                UBlockExtensionAction, UBlockExtensionRemove, "uBlock Origin Lite");
            ExtensionOperationStatus.Text = errorMessage ?? (package is null ? "" : "Reload open pages to apply the change.");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ExtensionOperationStatus.Text = "Install the Microsoft Edge WebView2 Runtime to manage extensions.";
        }
        catch (Exception error) when (IsExtensionError(error))
        {
            ExtensionOperationStatus.Text = $"Couldn’t open browser extension settings. {error.Message}";
        }
    }

    private void UpdateExtensionRow(BrowserExtensionPackage package, IReadOnlyList<CoreWebView2BrowserExtension> extensions,
        TextBlock status, Button action, Button remove, string name)
    {
        var extension = package.FindInstalled(BrowserPackageDirectory, extensions);
        var available = File.Exists(package.GetArchive(runtimeRoot));
        status.Text = extension is null
            ? available ? "Available to install" : "Package unavailable"
            : extension.IsEnabled ? "Enabled" : "Disabled";
        var label = extension is null ? "Install" : extension.IsEnabled ? "Disable" : "Enable";
        action.Content = label;
        AutomationProperties.SetName(action, $"{label} {name}");
        action.IsEnabled = available || extension is not null;
        remove.Visibility = extension is null ? Visibility.Collapsed : Visibility.Visible;
        remove.IsEnabled = extension is not null;
        AutomationProperties.SetName(remove, $"Remove {name}");
    }

    private static bool IsExtensionError(Exception error) =>
        error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException;
}
