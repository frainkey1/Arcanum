using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private Task<CoreWebView2Environment>? browserEnvironment;
    private Task? extensionOperation;

    private string BrowserProfileDirectory =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(preferencesFile))!, "Browser");

    private string BrowserPackageDirectory =>
        Path.Combine(Path.GetDirectoryName(BrowserProfileDirectory)!, "BrowserExtensions");

    private string BrowserExtensionReceipts => Path.Combine(BrowserPackageDirectory, "local");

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

    private async void BrowserSettings_Click(object sender, RoutedEventArgs e) =>
        await ShowBrowserSettingsAsync(openExtensions: false);

    private async void OpenBrowserExtensionsSettings() => await ShowBrowserSettingsAsync(openExtensions: true);

    private async Task ShowBrowserSettingsAsync(bool openExtensions)
    {
        ShowPage(BrowserSettingsView);
        RefreshBrowserAccessControls();
        var refresh = extensionOperation ?? RunExtensionOperationAsync();
        if (openExtensions)
            await Dispatcher.InvokeAsync(() => BrowserExtensionsHeading.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded);
        await refresh;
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
            if (kinds.HasFlag(CoreWebView2BrowsingDataKinds.BrowsingHistory))
                AddressHistory.Clear();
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

    private async void LoadBrowserExtension_Click(object sender, RoutedEventArgs e)
    {
        if (extensionOperation is not null || closing)
            return;
        var picker = new OpenFolderDialog { Title = "Choose an unpacked browser extension folder" };
        if (picker.ShowDialog(this) != true)
            return;
        var folder = picker.FolderName;
        BrowserExtensionManifest manifest;
        try { manifest = BrowserExtensionManifest.Read(folder); }
        catch (Exception error) when (IsExtensionError(error))
        {
            ExtensionOperationStatus.Text = $"Couldn’t install the extension. {error.Message}";
            return;
        }
        if (ConfirmBrowserExtension(manifest))
            await InstallBrowserExtensionAsync(folder);
    }

    private bool ConfirmBrowserExtension(BrowserExtensionManifest manifest, bool fromChromeStore = false, bool updating = false)
    {
        var confirmation = updating
            ? $"Update {manifest.Name} to {manifest.Version}? This version requests additional access."
            : $"Install {manifest.Name} in Arcanum?";
        if (fromChromeStore)
            confirmation += "\n\nSource: Chrome Web Store (verified)";
        if (manifest.AccessSummary.Length > 0)
            confirmation += $"\n\nRequested access\n{manifest.AccessSummary}";
        if (manifest.HasToolbarAction)
            confirmation += "\n\nThe extension’s toolbar action is unavailable in Arcanum.";
        return MessagePrompt.Show(this, confirmation, updating ? "Update browser extension" : "Install browser extension", MessageBoxButton.OKCancel,
            MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    internal Task InstallBrowserExtensionAsync(string folder) => RunExtensionOperationAsync(profile =>
        InstallManagedBrowserExtensionAsync(profile, folder));

    private async Task InstallManagedBrowserExtensionAsync(CoreWebView2Profile profile, string folder, string? expectedId = null)
    {
        BrowserExtensionManifest.Read(folder);
        Directory.CreateDirectory(BrowserExtensionReceipts);
        var extension = await profile.AddBrowserExtensionAsync(folder);
        try
        {
            if (expectedId is not null && extension.Id != expectedId)
                throw new InvalidDataException("WebView2 returned a different extension ID.");
            File.WriteAllText(Path.Combine(BrowserExtensionReceipts, extension.Id), expectedId ?? string.Empty);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await extension.RemoveAsync();
            throw;
        }
    }

    private static BrowserExtensionPackage SelectedPackage(object sender) =>
        ((Button)sender).Tag as string == BrowserExtensionPackage.DuckDuckGo.Key
            ? BrowserExtensionPackage.DuckDuckGo
            : BrowserExtensionPackage.UBlock;

    private Task RunExtensionOperationAsync(BrowserExtensionPackage package, bool remove = false) =>
        RunExtensionOperationAsync(async profile =>
        {
            var extension = package.FindInstalled(BrowserPackageDirectory, await profile.GetBrowserExtensionsAsync());
            if (remove)
            {
                if (extension is not null)
                {
                    await extension.RemoveAsync();
                    ClearBrowserExtensionPin(extension.Id);
                }
            }
            else if (extension is null)
                await package.InstallAsync(profile, BrowserPackageDirectory, runtimeRoot);
            else
                await extension.EnableAsync(!extension.IsEnabled);
        });

    private async Task RunExtensionOperationAsync(Func<CoreWebView2Profile, Task>? change = null, Func<string>? completedStatus = null)
    {
        if (extensionOperation is not null || closing)
            return;
        extensionOperation = UpdateBrowserExtensionsAsync(change, completedStatus);
        try { await extensionOperation; }
        finally { extensionOperation = null; }
    }

    private async Task UpdateBrowserExtensionsAsync(Func<CoreWebView2Profile, Task>? change, Func<string>? completedStatus)
    {
        DuckDuckGoExtensionAction.IsEnabled = UBlockExtensionAction.IsEnabled = false;
        DuckDuckGoExtensionRemove.IsEnabled = UBlockExtensionRemove.IsEnabled = false;
        LoadBrowserExtensionButton.IsEnabled = LocalBrowserExtensions.IsEnabled = CheckChromeStoreUpdatesButton.IsEnabled = false;
        ExtensionOperationStatus.Text = change is null ? "Checking extensions…" : "Updating extension…";
        string? errorMessage = null;
        try
        {
            if (extensionToolbarRefresh is { } toolbarRefresh)
                await toolbarRefresh;
            var profile = await ReadBrowserProfileAsync();
            await RecoverChromeStoreReplacementsAsync(profile);
            if (change is not null)
            {
                try
                {
                    await change(profile);
                }
                catch (Exception error) when (IsExtensionError(error))
                {
                    errorMessage = $"Couldn’t update the extension. {error.Message}";
                }
            }

            var extensions = await profile.GetBrowserExtensionsAsync();
            var duckDuckGo = UpdateExtensionRow(BrowserExtensionPackage.DuckDuckGo, extensions, DuckDuckGoExtensionStatus,
                DuckDuckGoExtensionAction, DuckDuckGoExtensionRemove, "DuckDuckGo");
            var uBlock = UpdateExtensionRow(BrowserExtensionPackage.UBlock, extensions, UBlockExtensionStatus,
                UBlockExtensionAction, UBlockExtensionRemove, "uBlock Origin Lite");
            DuckDuckGoExtensionCard.Tag = duckDuckGo;
            UBlockExtensionCard.Tag = uBlock;
            ShowLocalExtensions(extensions.Where(extension => extension.Id != duckDuckGo && extension.Id != uBlock &&
                File.Exists(Path.Combine(BrowserExtensionReceipts, extension.Id))));
            RefreshExtensionToolbars(extensions, duckDuckGo, uBlock);
            LoadBrowserExtensionButton.IsEnabled = LocalBrowserExtensions.IsEnabled = CheckChromeStoreUpdatesButton.IsEnabled = true;
            ExtensionOperationStatus.Text = errorMessage ?? completedStatus?.Invoke() ??
                (change is null ? "" : "Reload open pages to apply the change.");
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

    private void ShowLocalExtensions(IEnumerable<CoreWebView2BrowserExtension> extensions)
    {
        LocalBrowserExtensions.Children.Clear();
        foreach (var extension in extensions.OrderBy(extension => extension.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var content = new StackPanel();
            content.Children.Add(new TextBlock
                { Text = extension.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var status = new TextBlock { Text = extension.IsEnabled ? "Enabled" : "Disabled", Margin = new Thickness(0, 4, 0, 8) };
            status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            content.Children.Add(status);
            if (chromeStoreNeedsConsent.ContainsKey(extension.Id))
            {
                var pending = new TextBlock
                {
                    Text = "Update available. Use Check for extension updates to review its new permissions.",
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
                };
                pending.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                content.Children.Add(pending);
            }

            var commands = new WrapPanel();
            var label = extension.IsEnabled ? "Disable" : "Enable";
            var toggle = new Button { Content = label, Margin = new Thickness(0, 0, 8, 0) };
            var remove = new Button { Content = "Remove" };
            AutomationProperties.SetName(toggle, $"{label} {extension.Name}");
            AutomationProperties.SetName(remove, $"Remove {extension.Name}");
            toggle.Click += async (_, _) => await RunExtensionOperationAsync(_ => extension.EnableAsync(!extension.IsEnabled));
            remove.Click += async (_, _) => await RunExtensionOperationAsync(async _ =>
            {
                var receipt = Path.Combine(BrowserExtensionReceipts, extension.Id);
                var storePath = ReadChromeStorePath(extension.Id);
                await extension.RemoveAsync();
                ClearBrowserExtensionPin(extension.Id);
                chromeStoreNeedsConsent.Remove(extension.Id);
                File.Delete(receipt);
                if (storePath is not null)
                    CleanChromeStoreStaging(storePath);
            });
            commands.Children.Add(toggle);
            if (CreateExtensionOptionsButton(extension) is { } options)
                commands.Children.Add(options);
            commands.Children.Add(remove);
            content.Children.Add(commands);

            var card = new Border
            {
                Child = content, Tag = extension.Id, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(14),
                CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1)
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel");
            card.SetResourceReference(Border.BorderBrushProperty, "Line");
            LocalBrowserExtensions.Children.Add(card);
        }
    }

    private string? UpdateExtensionRow(BrowserExtensionPackage package, IReadOnlyList<CoreWebView2BrowserExtension> extensions,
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
        return extension?.Id;
    }

    private static bool IsExtensionError(Exception error) =>
        error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException;
}
