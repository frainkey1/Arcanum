using System.IO;
using System.Security.Cryptography;
using Arcanum.LocalServices;

internal static class LocalVoiceSynthesisChecks
{
    public static async Task RunAsync(string runtime)
    {
        const string sample = "Hello. Here is a short preview of how this voice sounds in Arcanum.";
        var engine = new LocalVoiceSynthesis(runtime);
        var voices = LocalVoiceSynthesis.Presets;
        Require(engine.IsReady && voices.Count == 8 && voices.Select(voice => voice.Speaker).Distinct().Count() == 8,
            "All eight named presets must map to distinct speakers in the bundled pack.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var audio = new Dictionary<string, (long Bytes, string Hash)>();
        foreach (var voice in voices)
            audio.Add(voice.Id, await Render(voice.Speaker, 0, 0));
        Require(audio.Values.Select(item => item.Hash).Distinct().Count() == 8,
            "All eight speakers must produce different audio for the same text.");
        var first = voices[0];
        var original = audio[first.Id];
        var higher = await Render(first.Speaker, 0, 3);
        var faster = await Render(first.Speaker, 6, 0);
        Require(original.Hash != higher.Hash && Math.Abs(original.Bytes - higher.Bytes) < 2048,
            "Pitch must alter samples without substantially changing the duration.");
        Require(faster.Bytes < original.Bytes, "Higher speed must shorten the preview.");
        Require(LocalVoiceSynthesis.SpeechChunks(new string('a', 1199) + "😀" + new string('s', 10))
            .All(chunk => !char.IsHighSurrogate(chunk[^1]) && !char.IsLowSurrogate(chunk[0])),
            "Splitting long speech must preserve Unicode characters.");
        Console.WriteLine("Eight distinct local speakers, independent pitch and speed, and Unicode chunking passed.");

        async Task<(long Bytes, string Hash)> Render(int speaker, int speed, int pitch)
        {
            var path = await engine.GenerateAsync(sample, speaker, speed, pitch, deadline.Token);
            try
            {
                await using var stream = File.OpenRead(path);
                Require(stream.Length > 44, "The generated WAV must contain audio.");
                return (stream.Length, Convert.ToHexString(await SHA256.HashDataAsync(stream, deadline.Token)));
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
