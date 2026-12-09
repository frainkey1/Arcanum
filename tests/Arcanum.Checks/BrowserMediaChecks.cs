using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Arcanum.Desktop;
using Microsoft.Web.WebView2.Core;

internal static class BrowserMediaChecks
{
    internal static async Task RunAsync(BrowserTabView tab, CoreWebView2 browser)
    {
        var link = InternetDownloadManager.GetDownloadLink("https://example.test/file%20name.zip?one=1&two=2");
        var launch = InternetDownloadManager.CreateStartInfo(@"C:\Program Files (x86)\Internet Download Manager\IDMan.exe", link!);
        if (launch.UseShellExecute || !launch.ArgumentList.SequenceEqual(new[] { "/d", link!.AbsoluteUri }) ||
            InternetDownloadManager.GetDownloadLink("file:///C:/secret.txt") is not null ||
            InternetDownloadManager.GetDownloadLink("https://user:pass@example.test/file.zip") is not null)
            throw new InvalidOperationException("IDM should receive one validated HTTP(S) URL without shell expansion.");

        var options = (Button)tab.FindName("BrowserOptionsButton");
        var status = (TextBlock)tab.FindName("BrowserStatus");
        var menuItem = options.ContextMenu.Items.OfType<MenuItem>().Single(item => item.Name == "MediaVolumeItem");
        var wave = Convert.ToBase64String(CreateAudio());
        var createPlayer = $$"""
            (async () => {
                const audio = document.createElement('audio');
                audio.id = 'arcanum-media-check';
                audio.src = 'data:audio/wav;base64,{{wave}}';
                audio.loop = true;
                document.body.append(audio);
                await audio.play();
                return !audio.paused;
            })()
            """;
        using var playback = JsonDocument.Parse(await browser.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression = createPlayer, userGesture = true, awaitPromise = true, returnByValue = true })));
        if (!playback.RootElement.GetProperty("result").TryGetProperty("value", out var playing) || !playing.GetBoolean())
            throw new InvalidOperationException("The browser audio fixture could not start playing.");

        try
        {
            menuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await UntilAsync(() => status.Text == "Media volume boosted to 150% for this player.", () => status.Text);
            if (await browser.ExecuteScriptAsync("document.getElementById('arcanum-media-check').muted") != "true")
                throw new InvalidOperationException("The boosted player should use the gain output without doubling its original output.");

            menuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await UntilAsync(() => status.Text == "Media volume reset.", () => status.Text);
            if (await browser.ExecuteScriptAsync("document.getElementById('arcanum-media-check').muted") != "false")
                throw new InvalidOperationException("Resetting the boost should restore the player’s original audio output.");
        }
        finally
        {
            await browser.ExecuteScriptAsync("document.getElementById('arcanum-media-check').remove()");
        }
        Console.WriteLine("Browser media boost and IDM argument handoff passed.");
    }

    private static async Task UntilAsync(Func<bool> condition, Func<string> status)
    {
        for (var attempt = 0; attempt < 45; attempt++)
        {
            if (condition())
                return;
            await Task.Delay(100);
        }
        throw new InvalidOperationException($"Browser media volume did not reach the expected state. {status()}");
    }

    private static byte[] CreateAudio()
    {
        const int sampleRate = 8000;
        const int sampleCount = 4000;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + sampleCount * sizeof(short));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * sizeof(short));
        writer.Write((short)sizeof(short));
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(sampleCount * sizeof(short));
        for (var sample = 0; sample < sampleCount; sample++)
            writer.Write((short)(600 * Math.Sin(2 * Math.PI * 440 * sample / sampleRate)));
        return stream.ToArray();
    }
}
