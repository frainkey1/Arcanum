using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace Arcanum.Desktop;

internal partial class BrowserTabView
{
    private const string MediaVolumeStateScript = """
        window[Symbol.for('arcanum.mediaVolume')]?.status ?? 'reset'
        """;

    private const string ToggleMediaVolumeScript = """
        (() => {
            const key = Symbol.for('arcanum.mediaVolume');
            const previous = window[key];
            if (previous?.stop) {
                previous.stop('reset');
                return 'reset';
            }

            const players = [...document.querySelectorAll('video, audio')].filter(media =>
                !media.paused && !media.ended && !media.muted && media.volume > 0 &&
                typeof media.captureStream === 'function');
            if (players.length === 0)
                return 'no player';

            // Capture only a player that exposes an audible track. Its normal output
            // stays untouched until the replacement output is ready.
            for (const media of players) {
                let tracks = [];
                let context;
                try {
                    tracks = media.captureStream().getTracks();
                    const audio = tracks.find(track => track.kind === 'audio' && !track.muted && track.readyState === 'live');
                    if (!audio) {
                        tracks.forEach(track => track.stop());
                        continue;
                    }
                    context = new AudioContext();
                    const source = context.createMediaStreamSource(new MediaStream([audio]));
                    const gain = context.createGain();
                    gain.gain.value = media.volume * 1.5;
                    source.connect(gain);
                    gain.connect(context.destination);

                    const listeners = new AbortController();
                    const state = {
                        status: 'starting',
                        stop(status) {
                            if (window[key] !== state)
                                return;
                            window[key] = { status };
                            listeners.abort();
                            tracks.forEach(track => track.stop());
                            if (state.status === 'boosted' && media.muted)
                                media.muted = false;
                            context.close().catch(() => {});
                        }
                    };
                    window[key] = state;
                    const options = { signal: listeners.signal };
                    const stop = () => state.stop('reset');
                    media.addEventListener('pause', stop, options);
                    media.addEventListener('ended', stop, options);
                    media.addEventListener('emptied', stop, options);
                    audio.addEventListener('mute', stop, options);
                    audio.addEventListener('ended', stop, options);
                    media.addEventListener('volumechange', () => {
                        if (state.status !== 'boosted')
                            return;
                        if (!media.muted)
                            stop();
                        else
                            gain.gain.value = media.volume * 1.5;
                    }, options);

                    const deadline = setTimeout(() => state.stop('audio blocked'), 1500);
                    context.resume().then(() => {
                        clearTimeout(deadline);
                        if (window[key] !== state)
                            return;
                        if (!media.isConnected || media.paused || media.muted || audio.muted || audio.readyState !== 'live') {
                            state.stop('no player');
                            return;
                        }
                        state.status = 'boosted';
                        media.muted = true;
                    }).catch(() => {
                        clearTimeout(deadline);
                        state.stop('audio blocked');
                    });
                    return 'starting';
                } catch {
                    tracks.forEach(track => track.stop());
                    context?.close().catch(() => {});
                }
            }
            return 'no accessible audio';
        })()
        """;

    private bool changingMediaVolume;

    private async void MediaVolume_Click(object sender, RoutedEventArgs e)
    {
        if (disposed || !pageReady || changingMediaVolume || WebPage.CoreWebView2 is not { } browser)
            return;

        var current = navigationVersion;
        changingMediaVolume = true;
        try
        {
            var result = await browser.ExecuteScriptAsync(ToggleMediaVolumeScript);
            for (var attempt = 0; result == "\"starting\"" && attempt < 30; attempt++)
            {
                await Task.Delay(60);
                if (disposed || navigationVersion != current)
                    return;
                result = await browser.ExecuteScriptAsync(MediaVolumeStateScript);
            }
            if (disposed || navigationVersion != current)
                return;
            ShowStatus(result switch
            {
                "\"boosted\"" => "Media volume boosted to 150% for this player.",
                "\"reset\"" => "Media volume reset.",
                "\"audio blocked\"" or "\"starting\"" => "Start playback in the page, then try the volume boost again.",
                _ => "No supported audio or video is playing in this page."
            });
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            if (!disposed && navigationVersion == current)
                ShowStatus("Media volume couldn’t be changed on this page.");
        }
        finally
        {
            changingMediaVolume = false;
        }
    }

    private void AddIdmLinkCommand(CoreWebView2 browser, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (disposed || !pageReady || !args.ContextMenuTarget.HasLinkUri ||
            InternetDownloadManager.GetDownloadLink(args.ContextMenuTarget.LinkUri) is not { } address ||
            InternetDownloadManager.FindExecutable() is not { } executable)
            return;

        var current = navigationVersion;
        var command = browser.Environment.CreateContextMenuItem("Send link to Internet Download Manager", null,
            CoreWebView2ContextMenuItemKind.Command);
        command.CustomItemSelected += (_, _) =>
        {
            if (disposed || navigationVersion != current || !IsVisible)
                return;
            try
            {
                using var process = Process.Start(InternetDownloadManager.CreateStartInfo(executable, address));
                ShowStatus(process is null ? "Internet Download Manager couldn’t be opened." : "Link sent to Internet Download Manager.");
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                ShowStatus("Internet Download Manager couldn’t be opened.");
            }
        };
        args.MenuItems.Insert(0, command);
    }
}
