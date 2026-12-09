using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class SubtitleMediaChecks
{
    internal static async Task RunAsync(string ffmpeg, string speechPack, string video, string image, string scratch)
    {
        var output = Directory.CreateDirectory(Path.Combine(scratch, $"subtitle-media-{Guid.NewGuid():N}")).FullName;
        var files = new LocalMediaFiles(ffmpeg);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var original = SHA256.HashData(File.ReadAllBytes(video));
        var info = await files.InspectAsync(video, token);
        Require(info.Video && info.Audio, "The fixture must contain both video and audio.");
        var captions = SubtitleTrack.Parse("""
            1
            00:00:00,450 --> 00:00:01,650
            Bonjour à tous.

            2
            00:00:02,000 --> 00:00:03,300
            The second caption.
            """);
        foreach (var extension in new[] { ".mp4", ".mkv" })
        {
            var embedded = Path.Combine(output, "embedded captions" + extension);
            await files.CombineAsync(video, captions, embedded, burnIn: false, token);
            var result = await files.InspectAsync(embedded, token);
            Require(result.Video && result.Audio && result.Subtitles.Count == 1, "Embed must preserve video and audio and add a caption track.");
            var extracted = await files.ExtractAsync(embedded, result.Subtitles.Single(), token);
            Require(extracted.Cues.SequenceEqual(captions.Cues), $"The {extension} subtitle round trip must preserve text and timings.");
        }

        var burned = Path.Combine(output, "burned captions.mp4");
        var encoded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var encodingProgress = new Progress<GenerationProgress>(update =>
        {
            if (update.Percentage is > 0 and < 100)
                encoded.TrySetResult(true);
        });
        await files.CombineAsync(video, captions, burned, burnIn: true, token, encodingProgress, info.Duration);
        Require(await encoded.Task.WaitAsync(TimeSpan.FromSeconds(2), token),
            "Video export should report measured FFmpeg progress.");
        var burnedInfo = await files.InspectAsync(burned, token);
        Require(burnedInfo.Video && burnedInfo.Audio && burnedInfo.Subtitles.Count == 0 &&
            new FileInfo(burned).Length > 0, "Burn-in must render into video and preserve its audio.");

        var transcribed = await files.TranscribeAsync(video, info.Duration, async (wave, cancellation) =>
        {
            await using var input = File.OpenRead(wave);
            return (await WhisperSpeechWorker.TranscribeAsync(speechPack, "en", input, cancellation)).SubRip;
        }, token);
        var speech = SubtitleTrack.Parse(transcribed);
        Require(speech.Cues.Any(cue => cue.Text.Contains("Americans", StringComparison.OrdinalIgnoreCase)),
            "Transcribing a video must return editable, timed speech captions.");
        await File.WriteAllTextAsync(Path.Combine(output, "transcribed.srt"), speech.ToSubRip(), token);

        var audio = Path.Combine(output, "audio.flac");
        await files.ConvertAsync(video, audio, info, token);
        Require(await files.InspectAsync(audio, token) is { Video: false, Audio: true },
            "Conversion from video to FLAC should export only audio.");
        var imageInfo = await files.InspectAsync(image, token);
        var webp = Path.Combine(output, "converted.webp");
        await files.ConvertAsync(image, webp, imageInfo, token);
        Require(await files.InspectAsync(webp, token) is { Image: true, Audio: false },
            "An image should convert to a readable WebP.");
        Require(SHA256.HashData(File.ReadAllBytes(video)).SequenceEqual(original),
            "Subtitle export and conversion must preserve the source.");
        Console.WriteLine($"Embedded and re-extracted exact SRT cues from MP4 and MKV, burned subtitles, transcribed video to SRT, and converted audio and images. {output}");
        await CheckPreviewAsync(files, video, captions);
    }

    private static async Task CheckPreviewAsync(LocalMediaFiles files, string video, SubtitleTrack captions)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            Exception? failure = null;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                var view = new SubtitleMediaView(() => files, (_, _, _) => Task.FromResult(""));
                var window = new Window { Content = view, Width = 420, Height = 720,
                    ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
                try
                {
                    window.Show();
                    await view.OpenMediaAsync(video);
                    var input = (TextBox)view.FindName("CaptionInput");
                    input.Text = captions.ToSubRip();
                    var seek = (Slider)view.FindName("SeekBar");
                    var timeout = DateTime.UtcNow.AddSeconds(12);
                    while (!seek.IsEnabled && DateTime.UtcNow < timeout)
                        await Task.Delay(40);
                    Require(seek.IsEnabled, "Windows did not open the fixture for subtitle preview.");
                    seek.Value = 0.7;
                    var preview = (TextBlock)view.FindName("PreviewCaption");
                    timeout = DateTime.UtcNow.AddSeconds(5);
                    while (!preview.Text.Contains("Bonjour", StringComparison.Ordinal) && DateTime.UtcNow < timeout)
                        await Task.Delay(40);
                    Require(preview.Text.Contains("Bonjour", StringComparison.Ordinal),
                        "Preview should show the caption at the selected video position.");
                    Console.WriteLine("WPF preview showed the correct caption after seeking.");
                }
                catch (Exception error) { failure = error; }
                finally
                {
                    await view.StopAsync();
                    window.Close();
                    app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.ApplicationIdle);
                }
            }));
            try { Dispatcher.Run(); }
            catch (Exception error) { failure ??= error; }
            if (failure is null)
                finished.TrySetResult();
            else
                finished.TrySetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }
}

