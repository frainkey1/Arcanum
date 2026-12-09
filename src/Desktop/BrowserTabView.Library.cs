using System.IO;
using System.Windows;
using System.Windows.Automation;

namespace Arcanum.Desktop;

internal partial class BrowserTabView
{
    public event Action? ExtensionsRequested;
    public event Action<string, string>? ChromeStoreInstallRequested;

    internal string? ChromeStoreListingId => ChromeWebStore.ListingId(WebPage.CoreWebView2?.Source);

    private void InstallChromeStoreExtension_Click(object sender, RoutedEventArgs e)
    {
        if (ChromeStoreListingId is { } id && WebPage.CoreWebView2 is { } browser)
            ChromeStoreInstallRequested?.Invoke(id, browser.Environment.BrowserVersionString);
    }

    private void BrowserExtensions_Click(object sender, RoutedEventArgs e) => ExtensionsRequested?.Invoke();

    private void BrowserHistory_Click(object sender, RoutedEventArgs e)
    {
        if (addressHistory is not null && Window.GetWindow(this) is { } owner)
            OpenLibrary(new BrowserLibraryDialog(owner, "History", addressHistory.GetRecent));
    }

    private void BrowserBookmarks_Click(object sender, RoutedEventArgs e)
    {
        if (bookmarks is not null && Window.GetWindow(this) is { } owner)
            OpenLibrary(new BrowserLibraryDialog(owner, "Bookmarks", bookmarks.GetRecent, bookmarks.Remove));
    }

    private void OpenLibrary(BrowserLibraryDialog dialog)
    {
        BrowserOptionsMenu.IsOpen = false;
        if (dialog.ShowDialog() == true && !disposed && dialog.SelectedAddress is { } address)
            Navigate(address);
    }

    private Uri? CurrentBookmarkAddress => pageReady && WebPage.CoreWebView2 is { } browser &&
        Uri.TryCreate(browser.Source, UriKind.Absolute, out var address) && BrowserBookmarks.CanBookmark(address) ? address : null;

    private void UpdateBookmarkButton()
    {
        var address = CurrentBookmarkAddress;
        var saved = address is not null && bookmarks?.Contains(address) == true;
        var label = saved ? "Remove bookmark" : "Bookmark this page";
        BookmarkPageButton.IsEnabled = address is not null && bookmarks is not null;
        BookmarkPageButton.Content = saved ? "★" : "☆";
        BookmarkPageButton.ToolTip = label;
        AutomationProperties.SetName(BookmarkPageButton, label);
    }

    private void BookmarkPage_Click(object sender, RoutedEventArgs e)
    {
        if (bookmarks is null || CurrentBookmarkAddress is not { } address)
            return;
        try
        {
            var saved = bookmarks.Contains(address);
            ShowStatus(bookmarks.Toggle(address, WebPage.CoreWebView2?.DocumentTitle)
                ? saved ? "Bookmark removed." : "Bookmark saved."
                : "The bookmark limit has been reached.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowStatus("The bookmark change couldn’t be saved.");
        }
    }
}
