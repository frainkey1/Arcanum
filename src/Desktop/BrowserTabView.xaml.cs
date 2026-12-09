using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

internal partial class BrowserTabView : UserControl, IDisposable
{
    private readonly Func<Task<CoreWebView2Environment>> getEnvironment;
    private readonly BrowserSearchSuggestions searchSuggestions;
    private readonly BrowserAddressHistory? addressHistory;
    private readonly BrowserBookmarks? bookmarks;
    private bool disposed;
    private bool reading;
    private bool modelAccess;
    private bool devTools;
    private bool pageReady;
    private bool pageHistoryReady;
    private int navigationVersion;
    private ulong currentNavigation;
    private CoreWebView2ContextMenuItem? askContextMenuItem;

    public BrowserTabView(Func<Task<CoreWebView2Environment>> getEnvironment, BrowserAddressHistory? history = null,
        BrowserBookmarks? bookmarks = null)
    {
        this.getEnvironment = getEnvironment;
        addressHistory = history;
        this.bookmarks = bookmarks;
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                StopSelectionSpeech();
        };
        if (bookmarks is not null)
            bookmarks.Changed += UpdateBookmarkButton;
        searchSuggestions = new BrowserSearchSuggestions(AddressBox, IsPredictionQuery, query => Navigate(CreateSearchAddress(query)),
            localAddresses: history is null ? null : history.Suggest, openAddress: Navigate);
        BrowserOptionsMenu.CustomPopupPlacementCallback = PlaceBrowserMenu;
    }

    public event Action<string>? TitleChanged;
    public event Action<Uri>? OpenInNewTab;
    public event Func<bool, Task>? AskArcanum;

    internal void SetAccess(bool allowModel, bool allowDevTools)
    {
        modelAccess = allowModel;
        devTools = allowDevTools;
        ReadPageItem.Visibility = allowModel ? Visibility.Visible : Visibility.Collapsed;
        DevToolsItem.Visibility = allowDevTools ? Visibility.Visible : Visibility.Collapsed;
        if (!disposed && WebPage.CoreWebView2 is { } browser)
            browser.Settings.AreDevToolsEnabled = allowDevTools;
    }

    private void OpenDevTools_Click(object sender, RoutedEventArgs e)
    {
        if (!disposed && devTools)
            WebPage.CoreWebView2?.OpenDevToolsWindow();
    }

    public static bool TryGetAddress(string input, [NotNullWhen(true)] out Uri? address)
    {
        var value = input.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out address) && IsWebAddress(address))
            return true;
        if (!value.Contains(':') && !value.Any(char.IsWhiteSpace) &&
            Uri.TryCreate($"https://{value}", UriKind.Absolute, out address) &&
            IsWebAddress(address) && address.Host.Contains('.'))
            return true;
        address = null;
        return false;
    }

    internal static Uri? ResolveNavigationInput(string input)
    {
        if (TryGetAddress(input, out var address))
            return address;

        return GetSearchQuery(input) is { } query ? CreateSearchAddress(query) : null;
    }

    internal static bool IsPredictionQuery(string input) => input.IndexOfAny(['/', '?', '#', '@']) < 0 &&
        (input.Any(char.IsWhiteSpace) || !input.Contains('.')) &&
        !TryGetAddress(input, out _) && GetSearchQuery(input) is not null;

    internal static Uri CreateSearchAddress(string query) =>
        new("https://duckduckgo.com/?q=" + Uri.EscapeDataString(query));

    private static string? GetSearchQuery(string input)
    {
        var query = input.Trim();
        var colon = query.IndexOf(':');
        if (query.Length is 0 or > 2048 || query.Any(char.IsControl) || query.Contains("://", StringComparison.Ordinal) ||
            query.Contains('\\') || query.StartsWith("/") ||
            colon > 0 && Uri.CheckSchemeName(query[..colon]))
            return null;

        return query;
    }

    internal static bool IsWebAddress(Uri uri) =>
        uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 &&
        !uri.OriginalString.Contains('\\');

    public async void Open(Uri address)
    {
        searchSuggestions.SetAddressText(address.AbsoluteUri);
        ShowStatus("Starting browser…");
        try
        {
            var environment = await getEnvironment();
            if (disposed)
                return;
            await WebPage.EnsureCoreWebView2Async(environment);
            if (disposed)
                return;
            var browser = WebPage.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.Settings.AreDevToolsEnabled = devTools;
            browser.ContextMenuRequested += (_, args) => AddBrowserSelectionCommands(browser, args);
            browser.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) || !IsWebAddress(next))
                {
                    args.Cancel = true;
                    ShowStatus("This tab opens HTTP and HTTPS addresses.");
                    return;
                }
                StopSelectionSpeech();
                currentNavigation = args.NavigationId;
                navigationVersion++;
                pageReady = false;
                pageHistoryReady = false;
                UpdateNavigation();
                ShowStatus("Loading…");
            };
            browser.NavigationCompleted += (_, args) =>
            {
                if (args.NavigationId != currentNavigation)
                    return;
                pageReady = args.IsSuccess;
                pageHistoryReady = args.IsSuccess && args.HttpStatusCode < 400;
                if (pageHistoryReady)
                    addressHistory?.Record(browser.Source, browser.DocumentTitle);
                UpdateNavigation();
                ShowStatus(args.IsSuccess ? "" : $"Page could not load ({args.WebErrorStatus}).");
            };
            browser.SourceChanged += (_, args) =>
            {
                searchSuggestions.SetAddressText(browser.Source);
                if (!args.IsNewDocument && pageHistoryReady)
                    addressHistory?.Record(browser.Source, browser.DocumentTitle);
                UpdateBookmarkButton();
            };
            browser.HistoryChanged += (_, _) => UpdateNavigation();
            browser.DocumentTitleChanged += (_, _) =>
            {
                var title = browser.DocumentTitle.Trim();
                var host = Uri.TryCreate(browser.Source, UriKind.Absolute, out var source) ? source.Host : address.Host;
                TitleChanged?.Invoke(title.Length == 0 ? host : title);
            };
            browser.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (args.IsUserInitiated && Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) && IsWebAddress(next))
                    OpenInNewTab?.Invoke(next);
            };
            browser.DownloadStarting += ConfirmDownload;
            ReloadButton.IsEnabled = true;
            BrowserOptionsButton.IsEnabled = true;
            browser.Navigate(address.AbsoluteUri);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (!disposed)
                ShowStatus("Install the Microsoft Edge WebView2 Runtime to open web tabs.");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (!disposed)
                ShowStatus($"Browser could not start. {error.Message}");
        }
    }

    private void ConfirmDownload(object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        var deferral = args.GetDeferral();
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                var file = Path.GetFileName(args.ResultFilePath);
                if (!disposed && IsVisible && ChromeStoreInstallRequested is { } install &&
                    ChromeStoreListingId is { } id && WebPage.CoreWebView2 is { } browser &&
                    string.Equals(Path.GetExtension(file), ".crx", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(args.DownloadOperation.Uri, UriKind.Absolute, out var packageUri) && ChromeWebStore.IsPackageSource(packageUri))
                {
                    args.Cancel = args.Handled = true;
                    var version = browser.Environment.BrowserVersionString;
                    _ = Dispatcher.BeginInvoke(new Action(() => install(id, version)));
                    return;
                }
                args.Cancel = disposed || !IsVisible || MessagePrompt.Show(Window.GetWindow(this),
                    $"Download “{file}” from this page?", "Browser download",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes;
                args.Handled = args.Cancel;
            }
            finally { deferral.Complete(); }
        }));
    }

    private void Address_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        AddressBox.SelectAll();
        e.Handled = true;
    }

    private void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (searchSuggestions.HandleKey(e.Key))
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        NavigateInput();
    }

    private void NavigateInput()
    {
        if (WebPage.CoreWebView2 is null)
            return;
        if (ResolveNavigationInput(AddressBox.Text) is { } address)
            Navigate(address);
        else
            ShowStatus("Enter a search query or a valid HTTP or HTTPS address.");
    }

    private void Navigate(Uri address) => WebPage.CoreWebView2?.Navigate(address.AbsoluteUri);

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (WebPage.CoreWebView2 is { CanGoBack: true } browser)
            browser.GoBack();
    }

    private void Forward_Click(object sender, RoutedEventArgs e)
    {
        if (WebPage.CoreWebView2 is { CanGoForward: true } browser)
            browser.GoForward();
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => WebPage.CoreWebView2?.Reload();

    private async void AskArcanum_Click(object sender, RoutedEventArgs e) => await AskAboutSelectionAsync();

    private async Task AskAboutSelectionAsync()
    {
        if (!disposed && pageReady && !reading && AskArcanum is { } ask)
            await ask(false);
    }

    private async void UsePageInChat_Click(object sender, RoutedEventArgs e)
    {
        if (!disposed && modelAccess && pageReady && !reading && AskArcanum is { } ask)
            await ask(true);
    }

    private void UpdateNavigation()
    {
        BackButton.IsEnabled = WebPage.CoreWebView2?.CanGoBack == true;
        ForwardButton.IsEnabled = WebPage.CoreWebView2?.CanGoForward == true;
        UseInChatButton.IsEnabled = pageReady && !reading;
        ReadPageItem.IsEnabled = pageReady && !reading;
        UpdateBookmarkButton();
    }

    public Task<BrowserExcerpt?> ReadSelectionAsync() => ReadBrowserTextAsync(wholePage: false);

    internal Task<BrowserExcerpt?> ReadPageAsync() =>
        modelAccess ? ReadBrowserTextAsync(wholePage: true) : Task.FromResult<BrowserExcerpt?>(null);

    private async Task<BrowserExcerpt?> ReadBrowserTextAsync(bool wholePage)
    {
        if (!pageReady || reading || disposed || WebPage.CoreWebView2 is not { } browser)
            return null;
        reading = true;
        var version = navigationVersion;
        var source = browser.Source;
        UpdateNavigation();
        try
        {
            var result = await browser.ExecuteScriptAsync(wholePage
                ? """
                  (() => {
                      const text = document.body?.innerText ?? "";
                      return { Url: location.href, Text: text.slice(0, 3200), TooLong: false };
                  })()
                  """
                : """
                (() => {
                    const text = window.getSelection()?.toString() ?? "";
                    return { Url: location.href, Text: text.length > 12000 ? "" : text, TooLong: text.length > 12000 };
                })()
                """);
            if (disposed || wholePage && !modelAccess || version != navigationVersion || source != browser.Source)
                return null;
            var selection = JsonSerializer.Deserialize<BrowserSelection>(result);
            if (selection?.Url != source || !Uri.TryCreate(source, UriKind.Absolute, out var address) || !IsWebAddress(address))
                return null;
            if (selection.TooLong)
            {
                ShowStatus("Select a shorter excerpt to add to the draft.");
                return null;
            }
            if (string.IsNullOrWhiteSpace(selection.Text))
            {
                ShowStatus(wholePage ? "This page has no visible text to share." : "Select text on the page first.");
                return null;
            }
            var title = string.Join(" ", browser.DocumentTitle.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return new BrowserExcerpt(title.Length == 0 ? address.Host : title, source, selection.Text.Trim());
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or JsonException)
        {
            if (!disposed)
                ShowStatus(wholePage ? "Page text could not be read." : "The selection could not be read. Select the text again.");
            return null;
        }
        finally
        {
            reading = false;
            if (!disposed)
                UpdateNavigation();
        }
    }

    public void ShowStatus(string message) => BrowserStatus.Text = message;

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        if (bookmarks is not null)
            bookmarks.Changed -= UpdateBookmarkButton;
        searchSuggestions.Dismiss();
        AddressBox.Clear();
        BrowserOptionsMenu.IsOpen = false;
        StopSelectionSpeech();
        WebPage.Dispose();
        askContextMenuItem = null;
    }

    private sealed record BrowserSelection(string Url, string Text, bool TooLong);
}

internal sealed record BrowserExcerpt(string Title, string Url, string Text);
