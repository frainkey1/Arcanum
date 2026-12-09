using System.IO;
using Arcanum.LocalServices;

internal static class VoiceChecks
{
    internal static void Run()
    {
        WindowsVoiceChecks.Run();
        var transcript = SpeechTranscript.Parse("""
            {
              "transcription": [
                { "offsets": { "from": 1500, "to": 3750 }, "text": " bonjour " },
                { "offsets": { "from": 4210, "to": 6200 }, "text": "à tous" }
              ]
            }
            """);
        var expected = "[00:00:01.500 – 00:00:03.750] bonjour" + Environment.NewLine
            + "[00:00:04.210 – 00:00:06.200] à tous";
        if (transcript.TimestampedText != expected || transcript.PlainText != "bonjour à tous")
            throw new InvalidOperationException("The speech transcript must preserve editable text and exact timestamp boundaries.");
        var subtitleText = transcript.SubRip;
        if (!subtitleText.Contains("00:00:01,500 --> 00:00:03,750", StringComparison.Ordinal))
            throw new InvalidOperationException("Timed speech should export valid SubRip cue timestamps.");
        var roundTrip = SubtitleTrack.Parse(subtitleText);
        if (roundTrip.Cues[1] != new SubtitleCue(4210, 6200, "à tous") ||
            roundTrip.Shift(-4000).Cues.Single() != new SubtitleCue(210, 2200, "à tous") ||
            roundTrip.Shift(-2000).Cues[0].Start != 0)
            throw new InvalidOperationException("SubRip round-trip and negative shifts must preserve cue text and timing.");
        var silent = SpeechTranscript.Parse("""
            {"transcription":[{"offsets":{"from":0,"to":1000},"text":" [BLANK_AUDIO] "}]}
            """);
        if (silent.PlainText.Length != 0 || silent.TimestampedText.Length != 0)
            throw new InvalidOperationException("Whisper's silence marker must not become a prompt.");
        Console.WriteLine("Speech transcript text, timestamps, and silence checks passed.");
    }

    internal static async Task RunPackAsync(string pack, string sample)
    {
        await using var english = File.OpenRead(sample);
        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new Progress<GenerationProgress>(update =>
        {
            if (update.Percentage == 100)
                completed.TrySetResult(true);
        });
        var transcript = await WhisperSpeechWorker.TranscribeAsync(pack, "en", english, CancellationToken.None, progress);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (!transcript.PlainText.Contains("my fellow Americans", StringComparison.OrdinalIgnoreCase)
            || !transcript.TimestampedText.StartsWith("[00:00:", StringComparison.Ordinal))
            throw new InvalidOperationException("The English speech pack must return text and timestamps for the JFK sample.");

        using var invalidAudio = new MemoryStream([0, 2, 4, 6, 8]);
        try
        {
            await WhisperSpeechWorker.TranscribeAsync(pack, "en", invalidAudio, CancellationToken.None);
            throw new InvalidOperationException("The speech worker accepted malformed audio.");
        }
        catch (InvalidDataException)
        {
        }

        await using var secondInput = File.OpenRead(sample);
        try
        {
            await WhisperSpeechWorker.TranscribeAsync(pack, "en", secondInput, new CancellationToken(canceled: true));
            throw new InvalidOperationException("The speech worker ignored cancellation.");
        }
        catch (OperationCanceledException)
        {
        }

        Console.WriteLine(transcript.TimestampedText);
        Console.WriteLine("Pinned English speech pack, malformed audio, and cancellation checks passed.");
    }
}
