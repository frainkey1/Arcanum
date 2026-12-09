using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

internal partial class BrowserTabView
{
    private CoreWebView2ContextMenuItem? copyPlainTextItem;
    private CoreWebView2ContextMenuItem? readSelectionItem;
    private CoreWebView2ContextMenuItem? stopSelectionSpeechItem;
    private CoreWebView2ContextMenuItem? translateSelectionItem;
    private string? menuSelection;
    private int menuSelectionVersion;
    private WindowsVoice? selectionSpeaker;
    private DispatcherTimer? selectionSpeechTimer;

    internal event Action<string>? TranslateSelectionRequested;

    private void AddBrowserSelectionCommands(CoreWebView2 browser, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (disposed || !pageReady)
            return;
        AddIdmLinkCommand(browser, args);
        var index = 0;
        var target = args.ContextMenuTarget;
        menuSelection = target.HasSelection ? target.SelectionText : null;
        menuSelectionVersion = navigationVersion;
        if (selectionSpeaker is not null)
        {
            if (stopSelectionSpeechItem is null)
            {
                stopSelectionSpeechItem = browser.Environment.CreateContextMenuItem(
                    "Stop reading aloud", null, CoreWebView2ContextMenuItemKind.Command);
                stopSelectionSpeechItem.CustomItemSelected += (_, _) =>
                {
                    StopSelectionSpeech();
                    ShowStatus("Reading stopped.");
                };
            }
            args.MenuItems.Insert(index++, stopSelectionSpeechItem);
        }
        if (string.IsNullOrWhiteSpace(menuSelection))
            return;

        copyPlainTextItem ??= CreateSelectionCommand(browser, "Copy as plain text", CopyPlainText);
        args.MenuItems.Insert(index++, copyPlainTextItem);
        if (target.IsEditable)
            return;
        readSelectionItem ??= CreateSelectionCommand(browser, "Read selection aloud", ReadSelectionAloud);
        args.MenuItems.Insert(index++, readSelectionItem);
        if (TranslateSelectionRequested is not null)
        {
            translateSelectionItem ??= CreateSelectionCommand(browser, "Translate selection…",
                text => TranslateSelectionRequested?.Invoke(text));
            args.MenuItems.Insert(index++, translateSelectionItem);
        }

        if (askContextMenuItem is null)
        {
            askContextMenuItem = browser.Environment.CreateContextMenuItem("Ask Arcanum", null,
                CoreWebView2ContextMenuItemKind.Command);
            askContextMenuItem.CustomItemSelected += async (_, _) => await AskAboutSelectionAsync();
        }
        args.MenuItems.Insert(index, askContextMenuItem);
    }

    private CoreWebView2ContextMenuItem CreateSelectionCommand(CoreWebView2 browser, string label, Action<string> action)
    {
        var item = browser.Environment.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
        item.CustomItemSelected += (_, _) =>
        {
            var text = menuSelection;
            var version = menuSelectionVersion;
            if (text is null)
                return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!disposed && IsVisible && pageReady && navigationVersion == version)
                    action(text);
            }));
        };
        return item;
    }

    private void CopyPlainText(string text)
    {
        try
        {
            Clipboard.SetText(text, TextDataFormat.UnicodeText);
            ShowStatus("Copied as plain text.");
        }
        catch (ExternalException)
        {
            ShowStatus("The clipboard is unavailable. Try again.");
        }
    }

    private void ReadSelectionAloud(string text)
    {
        if (text.Length > 12_000)
        {
            ShowStatus("Select a shorter passage to read aloud.");
            return;
        }

        StopSelectionSpeech();
        try
        {
            selectionSpeaker = new WindowsVoice();
            selectionSpeaker.Play(text, null, null, 0, 0);
            selectionSpeechTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            selectionSpeechTimer.Tick += (_, _) =>
            {
                try
                {
                    if (selectionSpeaker?.Finished == true)
                        StopSelectionSpeech();
                }
                catch (COMException)
                {
                    StopSelectionSpeech();
                    ShowStatus("Windows speech playback stopped.");
                }
            };
            selectionSpeechTimer.Start();
            ShowStatus("Reading selection aloud…");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            StopSelectionSpeech();
            ShowStatus("Windows could not read the selection aloud.");
        }
    }

    private void StopSelectionSpeech()
    {
        selectionSpeechTimer?.Stop();
        selectionSpeechTimer = null;
        if (selectionSpeaker is not { } speaker)
            return;
        selectionSpeaker = null;
        try { speaker.Stop(); }
        catch (COMException) { }
        finally { speaker.Dispose(); }
        if (BrowserStatus.Text == "Reading selection aloud…")
            ShowStatus("");
    }
}
