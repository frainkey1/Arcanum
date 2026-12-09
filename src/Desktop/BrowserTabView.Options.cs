using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class BrowserTabView
{
    private bool capturingScreenshot;

    public bool ComposerHidden { get; set; }
    public event Action? ComposerVisibilityChanged;

    internal static CustomPopupPlacement[] PlaceBrowserMenu(Size menu, Size button, Point offset) =>
    [
        new(new Point(button.Width - menu.Width, button.Height + 4), PopupPrimaryAxis.Vertical),
        new(new Point(button.Width - menu.Width, -menu.Height - 4), PopupPrimaryAxis.Vertical)
    ];

    private void BrowserOptions_Click(object sender, RoutedEventArgs e)
    {
        BrowserOptionsMenu.PlacementTarget = BrowserOptionsButton;
        BrowserOptionsMenu.IsOpen = !BrowserOptionsMenu.IsOpen;
    }

    private void BrowserOptions_Opened(object sender, RoutedEventArgs e)
    {
        FindItem.IsEnabled = PrintItem.IsEnabled = pageReady;
        ScreenshotItem.IsEnabled = pageReady && !capturingScreenshot;
        MediaVolumeItem.IsEnabled = pageReady && !changingMediaVolume;
        ComposerVisibilityItem.Header = ComposerHidden ? "Show composer" : "Hide composer";
        InstallChromeStoreExtensionItem.Visibility = ChromeStoreListingId is not null && ChromeStoreInstallRequested is not null
            ? Visibility.Visible : Visibility.Collapsed;
        var zoom = WebPage.ZoomFactor;
        ZoomInItem.IsEnabled = zoom < 3;
        ZoomOutItem.IsEnabled = zoom > 0.5;
        ZoomResetItem.IsEnabled = zoom != 1;
        ZoomResetItem.Header = zoom == 1 ? "Reset zoom (100%)" : $"Reset zoom ({zoom * 100:0}% → 100%)";
    }

    private async void Find_Click(object sender, RoutedEventArgs e)
    {
        if (!pageReady || WebPage.CoreWebView2 is not { } browser)
            return;
        try
        {
            var options = browser.Environment.CreateFindOptions();
            options.FindTerm = "";
            await browser.Find.StartAsync(options);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            if (!disposed)
                ShowStatus("Find in page is unavailable on this page or browser runtime.");
        }
    }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (!pageReady)
            return;
        try
        {
            WebPage.CoreWebView2?.ShowPrintUI(CoreWebView2PrintDialogKind.System);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            ShowStatus("The print dialog couldn’t open.");
        }
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) =>
        WebPage.ZoomFactor = Math.Min(3, Math.Round(WebPage.ZoomFactor + 0.1, 2));

    private void ZoomOut_Click(object sender, RoutedEventArgs e) =>
        WebPage.ZoomFactor = Math.Max(0.5, Math.Round(WebPage.ZoomFactor - 0.1, 2));

    private void ZoomReset_Click(object sender, RoutedEventArgs e) => WebPage.ZoomFactor = 1;

    private void ComposerVisibility_Click(object sender, RoutedEventArgs e)
    {
        ComposerHidden = !ComposerHidden;
        ComposerVisibilityChanged?.Invoke();
    }

    internal Task CaptureScreenshotAsync(Stream destination)
    {
        if (!pageReady || WebPage.CoreWebView2 is not { } browser)
            throw new InvalidOperationException("Open a page before taking a screenshot.");
        return browser.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, destination);
    }

    private async void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        if (!pageReady || capturingScreenshot)
            return;
        capturingScreenshot = true;
        var version = navigationVersion;
        try
        {
            using var screenshot = new MemoryStream();
            await CaptureScreenshotAsync(screenshot);
            if (disposed || !IsVisible || version != navigationVersion || Window.GetWindow(this) is not { } owner)
                return;
            var dialog = new SaveFileDialog
            {
                Title = "Save page screenshot",
                FileName = "Page screenshot.png",
                DefaultExt = ".png",
                Filter = "PNG image (*.png)|*.png",
                AddExtension = true
            };
            if (dialog.ShowDialog(owner) != true)
                return;
            await File.WriteAllBytesAsync(dialog.FileName, screenshot.ToArray());
            if (!disposed)
                ShowStatus("Screenshot saved.");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (!disposed)
                ShowStatus("The page screenshot couldn’t be saved.");
        }
        finally
        {
            capturingScreenshot = false;
        }
    }
}
