using System.IO;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private BrowserExtensionShortcut[] browserExtensionShortcuts = [];
    private Task<bool>? extensionToolbarRefresh;

    private string[] BrowserExtensionPins => desktopPreferences.PinnedBrowserExtensions ?? [];

    private void ConfigureBrowserExtensionToolbar(BrowserExtensionToolbar toolbar)
    {
        toolbar.Configure(RefreshExtensionToolbarAsync, ToggleBrowserExtensionPin,
            OpenBrowserExtensionShortcut, OpenBrowserExtensionsSettings);
        toolbar.SetExtensions(browserExtensionShortcuts, BrowserExtensionPins);
    }

    private async Task<bool> RefreshExtensionToolbarAsync()
    {
        if (closing)
            return false;
        if (extensionOperation is { } operation)
            await operation;
        if (closing)
            return false;
        if (extensionToolbarRefresh is { } pending)
            return await pending;
        extensionToolbarRefresh = ReadExtensionShortcutsAsync();
        try { return await extensionToolbarRefresh; }
        finally { extensionToolbarRefresh = null; }
    }

    private async Task<bool> ReadExtensionShortcutsAsync()
    {
        try
        {
            var profile = await ReadBrowserProfileAsync();
            var extensions = await profile.GetBrowserExtensionsAsync();
            if (closing)
                return false;
            RefreshExtensionToolbars(extensions,
                BrowserExtensionPackage.DuckDuckGo.FindInstalled(BrowserPackageDirectory, extensions)?.Id,
                BrowserExtensionPackage.UBlock.FindInstalled(BrowserPackageDirectory, extensions)?.Id);
            return true;
        }
        catch (Exception error) when (IsExtensionError(error) || error is WebView2RuntimeNotFoundException)
        {
            return false;
        }
    }

    private void RefreshExtensionToolbars(IReadOnlyList<CoreWebView2BrowserExtension> extensions, string? duckDuckGo, string? uBlock)
    {
        browserExtensionShortcuts = extensions
            .Where(extension => extension.Id == duckDuckGo || extension.Id == uBlock ||
                File.Exists(Path.Combine(BrowserExtensionReceipts, extension.Id)))
            .Select(extension => new BrowserExtensionShortcut(extension.Id, extension.Name, extension.IsEnabled,
                GetExtensionOptionsAddress(extension)))
            .OrderBy(extension => extension.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        UpdateBrowserExtensionToolbars();
    }

    private void UpdateBrowserExtensionToolbars()
    {
        foreach (var page in WorkspacePages.Children)
        {
            var toolbar = page switch
            {
                BrowserTabView browser => browser.ExtensionToolbar,
                WorkspaceStartView start => start.ExtensionToolbar,
                _ => null
            };
            toolbar?.SetExtensions(browserExtensionShortcuts, BrowserExtensionPins);
        }
    }

    private bool ToggleBrowserExtensionPin(string id)
    {
        if (closing || !browserExtensionShortcuts.Any(extension => extension.Id == id))
            return false;
        var pins = BrowserExtensionPins;
        return SaveBrowserExtensionPins(pins.Contains(id, StringComparer.Ordinal)
            ? pins.Where(pin => pin != id).ToArray()
            : [.. pins, id]);
    }

    private void ClearBrowserExtensionPin(string id)
    {
        if (BrowserExtensionPins.Contains(id, StringComparer.Ordinal))
            SaveBrowserExtensionPins(BrowserExtensionPins.Where(pin => pin != id).ToArray());
    }

    private bool SaveBrowserExtensionPins(string[] pins)
    {
        var previous = desktopPreferences;
        desktopPreferences = previous with { PinnedBrowserExtensions = pins };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            return false;
        }
        UpdateBrowserExtensionToolbars();
        return true;
    }

    private async void OpenBrowserExtensionShortcut(BrowserExtensionShortcut entry)
    {
        var current = browserExtensionShortcuts.FirstOrDefault(extension => extension.Id == entry.Id);
        if (current?.Options is { } uri)
        {
            OpenBrowserExtensionOptions(current.Name, uri);
            return;
        }
        await ShowBrowserSettingsAsync(openExtensions: true);
        var card = LocalBrowserExtensions.Children.OfType<System.Windows.Controls.Border>()
            .Append(DuckDuckGoExtensionCard).Append(UBlockExtensionCard)
            .FirstOrDefault(candidate => Equals(candidate.Tag, entry.Id));
        if (card is not null && card.IsVisible)
            card.BringIntoView();
    }
}
