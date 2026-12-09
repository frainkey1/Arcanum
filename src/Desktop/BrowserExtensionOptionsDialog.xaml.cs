using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

internal partial class BrowserExtensionOptionsDialog : Window
{
    private readonly Func<Task<CoreWebView2Environment>> getEnvironment;
    private readonly Uri address;
    private bool closed;
    private ulong activeNavigation;

    internal BrowserExtensionOptionsDialog(Window owner, string extensionName, Uri address, Func<Task<CoreWebView2Environment>> getEnvironment)
    {
        InitializeComponent();
        Owner = owner;
        Title = $"{extensionName} options";
        this.address = address;
        this.getEnvironment = getEnvironment;
    }

    internal static Uri? FindAddress(string id, string folder)
    {
        if (!ChromeWebStore.IsExtensionId(id))
            return null;
        var manifest = Path.Combine(folder, "manifest.json");
        try
        {
            if (!File.Exists(manifest) || new FileInfo(manifest).Length > 1024 * 1024)
                return null;
            using var stream = File.OpenRead(manifest);
            using var json = JsonDocument.Parse(stream);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var root = json.RootElement;
            var optionsPage = root.TryGetProperty("options_ui", out var ui) && ui.ValueKind == JsonValueKind.Object &&
                ui.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.String
                ? page.GetString()
                : root.TryGetProperty("options_page", out var legacy) && legacy.ValueKind == JsonValueKind.String
                    ? legacy.GetString() : null;
            if (string.IsNullOrWhiteSpace(optionsPage))
                return null;
            var parts = optionsPage.Split('/');
            if (parts.Any(part => part is "" or "." or ".." ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith('.') || part.EndsWith(' ')))
                return null;
            return File.Exists(Path.Combine(folder, Path.Combine(parts)))
                ? new Uri($"chrome-extension://{id}/{string.Join("/", parts.Select(Uri.EscapeDataString))}") : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    private async void LoadOptionsAsync(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadOptionsAsync;
        SetStatus("Loading extension options…");
        try
        {
            var environment = await getEnvironment();
            if (closed)
                return;
            await OptionsPage.EnsureCoreWebView2Async(environment);
            if (closed)
                return;

            var browser = OptionsPage.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
            browser.NavigationStarting += (_, args) =>
            {
                if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) && AllowsTopLevelNavigation(next))
                {
                    activeNavigation = args.NavigationId;
                    return;
                }
                args.Cancel = true;
                SetStatus("This window only opens the extension’s designated options page.");
            };
            browser.FrameNavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var next) || !IsSameExtension(next))
                    args.Cancel = true;
            };
            browser.NavigationCompleted += (_, args) =>
            {
                if (!closed && args.NavigationId == activeNavigation && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    SetStatus(args.IsSuccess ? "" : "The extension options page couldn’t load.");
            };
            browser.Navigate(address.AbsoluteUri);
        }
        catch (Exception error) when (error is WebView2RuntimeNotFoundException or COMException or InvalidOperationException
            or IOException or UnauthorizedAccessException)
        {
            if (!closed)
                SetStatus("The browser runtime couldn’t open the extension options.");
        }
    }

    private bool IsSameExtension(Uri uri) => uri.Scheme == address.Scheme && uri.Host == address.Host &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0;

    internal bool AllowsTopLevelNavigation(Uri uri) => IsSameExtension(uri) && uri.AbsolutePath == address.AbsolutePath;

    private void SetStatus(string text)
    {
        OptionsStatus.Text = text;
        OptionsStatus.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        OptionsPage.Dispose();
        base.OnClosed(e);
    }
}
