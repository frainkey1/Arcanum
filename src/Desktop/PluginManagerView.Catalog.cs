using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class PluginManagerView
{
    private readonly McpDiscoveryCatalog discovery = new();
    private readonly List<McpDiscoveryEntry> catalogEntries = [];
    private string? catalogCursor;
    private string catalogQuery = "";
    private bool catalogIncludesHosted;
    private bool catalogSearching;
    private int picksShown;

    private async void BrowseCatalog_Click(object sender, RoutedEventArgs e)
    {
        CatalogPanel.Visibility = CatalogPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (CatalogPanel.Visibility == Visibility.Visible && !catalogSearching)
            await SearchCatalogAsync(append: false);
    }

    private async void CatalogMode_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            await SearchCatalogAsync(append: false);
    }

    private async void SearchCatalog_Click(object sender, RoutedEventArgs e) => await SearchCatalogAsync(append: false);
    private async void MoreCatalog_Click(object sender, RoutedEventArgs e) => await SearchCatalogAsync(append: true);

    private async void CatalogSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await SearchCatalogAsync(append: false);
    }

    private async Task SearchCatalogAsync(bool append)
    {
        if (catalogSearching)
            return;
        var oneClick = CatalogOneClick.IsChecked == true;
        CatalogResults.Visibility = oneClick ? Visibility.Collapsed : Visibility.Visible;
        OneClickPanel.Visibility = oneClick ? Visibility.Visible : Visibility.Collapsed;
        var searchRegistry = CatalogAll.IsChecked == true;
        CatalogHosted.Visibility = searchRegistry ? Visibility.Visible : Visibility.Collapsed;
        CatalogRegistryHint.Visibility = CatalogHosted.Visibility;
        if (!searchRegistry)
        {
            var query = CatalogSearch.Text.Trim();
            picksShown = append && query == catalogQuery ? picksShown + 25 : 25;
            catalogQuery = query;
            if (oneClick)
            {
                RenderOneClick();
                return;
            }

            var popular = CatalogPopular.IsChecked == true;
            var picks = McpDiscoveryCatalog.FindPicks(query, popular);
            CatalogResults.ItemsSource = picks.Take(picksShown).ToArray();
            CatalogMoreButton.Content = "Show _more";
            CatalogMoreButton.Visibility = picksShown < picks.Length ? Visibility.Visible : Visibility.Collapsed;
            CatalogStatus.Text = picks.Length == 0 ? "No matches. Choose All plugins to search the registry." :
                $"Showing {Math.Min(picksShown, picks.Length)} of {picks.Length}" + (popular ? " · Ranked by GitHub stars" : "");
            return;
        }

        if (append && catalogCursor is null)
            return;
        CatalogMoreButton.Content = "Search _more";
        catalogSearching = true;
        CatalogModes.IsEnabled = false;
        CatalogSearchButton.IsEnabled = CatalogMoreButton.IsEnabled = false;
        CatalogSearch.IsEnabled = CatalogHosted.IsEnabled = false;
        CatalogStatus.Text = "Searching the MCP Registry…";
        try
        {
            if (!append)
            {
                catalogQuery = CatalogSearch.Text.Trim();
                catalogIncludesHosted = CatalogHosted.IsChecked == true;
                catalogCursor = null;
                catalogEntries.Clear();
                CatalogResults.ItemsSource = null;
            }

            // Scan several registry pages in one request cycle when the default filter is selective.
            var pageEntries = new List<McpDiscoveryEntry>();
            var cursor = catalogCursor;
            for (var page = 0; page < 5; page++)
            {
                var result = await discovery.SearchAsync(catalogQuery, catalogIncludesHosted, cursor);
                pageEntries.AddRange(result.Entries);
                cursor = result.NextCursor;
                if (cursor is null || pageEntries.Count >= 12)
                    break;
            }
            catalogCursor = cursor;
            catalogEntries.AddRange(pageEntries);
            CatalogResults.ItemsSource = catalogEntries.DistinctBy(entry => entry.ProjectPage)
                .OrderBy(entry => entry.Setup.StartsWith("Hosted", StringComparison.Ordinal)).ToArray();
            CatalogStatus.Text = catalogEntries.Count > 0 ? "" : catalogCursor is null
                ? "No matching plugins. Try a different search or include hosted services."
                : "No matches on these pages. Choose Search more to continue.";
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or
            OperationCanceledException or ArgumentException)
        {
            CatalogStatus.Text = "Could not load the plugin catalog. Try searching again.";
        }
        finally
        {
            catalogSearching = false;
            CatalogModes.IsEnabled = true;
            CatalogSearchButton.IsEnabled = CatalogMoreButton.IsEnabled = true;
            CatalogSearch.IsEnabled = CatalogHosted.IsEnabled = true;
            CatalogMoreButton.Visibility = catalogCursor is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void RenderOneClick()
    {
        var entries = McpOneClickCatalog.Find(catalogQuery);
        var installed = (Installed.ItemsSource as Row[] ?? []).ToDictionary(row => row.Plugin.Id, row => row.Plugin);
        OneClickResults.ItemsSource = entries.Take(picksShown).Select(entry =>
            new OneClickRow(entry, installed.GetValueOrDefault(entry.Id))).ToArray();
        CatalogStatus.Text = entries.Length == 0 ? "No matching one-click plugins." :
            $"Showing {Math.Min(picksShown, entries.Length)} of {entries.Length}";
        CatalogMoreButton.Content = "Show _more";
        CatalogMoreButton.Visibility = picksShown < entries.Length ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OneClickAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: OneClickRow row } || manager is null || busy)
            return;
        var entry = row.Entry;
        var installing = row.Installed is null;
        CatalogActionStatus.Text = installing ? $"Installing {entry.Name}…" : $"Activating {entry.Name}…";
        var progress = new Progress<int>(percent =>
        {
            if (busy)
                CatalogActionStatus.Text = $"Downloading {entry.Name} · {percent}%";
        });
        await UseManager(CatalogActionStatus.Text, async service =>
        {
            var plugin = installing ? await service.InstallCatalogPluginAsync(entry.Id, progress) :
                await service.SetEnabledAsync(entry.Id, true);
            Refresh(plugin.Id);
            return installing && !plugin.Enabled ? $"Installed {plugin.Name}. Select Activate to use it."
                : $"Activated {plugin.Name}. Choose which projects can use it in Project plugin access.";
        });
        CatalogActionStatus.Text = Message.Text;
    }

    private void OneClickProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: OneClickRow { Entry.ProjectPage: { } page } })
            OpenCatalogPage(page);
    }

    private sealed record OneClickRow(McpOneClickEntry Entry, McpPlugin? Installed)
    {
        public string Action => Installed is null
            ? McpOneClickCatalog.CanInstall(Entry) ? "Install" : "Unavailable on this PC"
            : Installed.Enabled ? "Activated" : "Activate";
        public bool CanAct => Installed is null ? McpOneClickCatalog.CanInstall(Entry) : !Installed.Enabled;
        public string Summary => Entry.Version is { } version
            ? string.Join(" · ", new[] { Entry.Category, $"Version {version}", Entry.Recipe?.Requirement }.OfType<string>())
            : $"{Entry.Category} · Included with Arcanum";
    }

    private void CatalogConnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: McpDiscoveryEntry { LocalAddress: { } address } entry })
            return;
        Connect_Click(sender, e);
        ConnectName.Text = entry.Name;
        ConnectAddress.Text = address;
        ConnectForm.BringIntoView();
    }

    private void CatalogProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: McpDiscoveryEntry entry })
            return;
        OpenCatalogPage(entry.ProjectPage);
    }

    private void OpenCatalogPage(Uri page)
    {
        try
        {
            Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            CatalogStatus.Text = "Could not open the plugin’s project page.";
        }
    }
}
