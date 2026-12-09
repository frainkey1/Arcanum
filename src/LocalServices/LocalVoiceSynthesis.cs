using System.Diagnostics;
using System.Globalization;

namespace Arcanum.LocalServices;

public sealed record LocalVoicePreset(string Id, string Label, int Speaker);

public sealed class LocalVoiceSynthesis(string runtimeRoot)
{
    private const string EngineDirectory = "sherpa-onnx-v1.13.6-win-x64-shared-MT-Release";
    private const string ModelDirectory = "kokoro-int8-multi-lang-v1_0";
    private static readonly string[] RequiredModelFiles = ["model.int8.onnx", "voices.bin", "tokens.txt"];
    private readonly string engine = Path.Combine(runtimeRoot, "local-tts", EngineDirectory, "bin", "sherpa-onnx-offline-tts.exe");
    private readonly string model = Path.Combine(runtimeRoot, "local-tts", ModelDirectory);

    // The distinct speaker IDs are from the voice index bundled with this Kokoro model.
    public static IReadOnlyList<LocalVoicePreset> Presets { get; } = Array.AsReadOnly<LocalVoicePreset>(
    [
        new("adrian", "Adrian · Male professional", 16),
        new("marcus", "Marcus · Male professional", 17),
        new("tyler", "Tyler · Male casual", 18),
        new("julian", "Julian · Male sensual", 12),
        new("eleanor", "Eleanor · Female professional", 9),
        new("naomi", "Naomi · Female professional", 0),
        new("maya", "Maya · Female casual", 3),
        new("camille", "Camille · Female sensual", 6)
    ]);

    public bool IsReady => File.Exists(engine) && Directory.Exists(Path.Combine(model, "espeak-ng-data")) &&
        RequiredModelFiles.All(name => File.Exists(Path.Combine(model, name)));

    public async Task<string> GenerateAsync(string text, int speaker, int speed, int pitch, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (!Presets.Any(voice => voice.Speaker == speaker))
            throw new ArgumentOutOfRangeException(nameof(speaker));
        if (!IsReady)
            throw new InvalidOperationException("The built-in local voice pack is unavailable.");

        token.ThrowIfCancellationRequested();
        var scratch = Path.Combine(Path.GetTempPath(), $"arcanum-voice-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        var output = scratch + ".wav";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        try
        {
            var parts = new List<string>();
            foreach (var chunk in SpeechChunks(text))
            {
                var path = Path.Combine(scratch, $"part-{parts.Count}.wav");
                await SpeakAsync(chunk, speaker, speed, path, deadline.Token).ConfigureAwait(false);
                parts.Add(path);
            }
            LocalVoiceWave.Write(parts, output, pitch, deadline.Token);
            return output;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            File.Delete(output);
            throw new TimeoutException("Local speech generation timed out.");
        }
        catch
        {
            File.Delete(output);
            throw;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    internal static IEnumerable<string> SpeechChunks(string text)
    {
        const int limit = 1200;
        var remaining = text.Replace('\0', ' ').Trim();
        while (remaining.Length > limit)
        {
            var split = remaining.LastIndexOfAny([' ', '\n', '\r', '\t'], limit - 1, limit);
            if (split < limit / 2)
                split = char.IsHighSurrogate(remaining[limit - 1]) ? limit - 1 : limit;
            yield return remaining[..split].TrimEnd();
            remaining = remaining[split..].TrimStart();
        }
        if (remaining.Length != 0)
            yield return remaining;
    }

    private async Task SpeakAsync(string text, int speaker, int speed, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(engine)
        {
            WorkingDirectory = model,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var rate = Math.Pow(1.085, Math.Clamp(speed, -10, 10)).ToString("0.###", CultureInfo.InvariantCulture);
        foreach (var argument in new[]
        {
            "--kokoro-model=model.int8.onnx", "--kokoro-voices=voices.bin", "--kokoro-tokens=tokens.txt",
            "--kokoro-data-dir=espeak-ng-data", "--kokoro-lang=en-us", $"--sid={speaker}", $"--speed={rate}",
            $"--num-threads={Math.Clamp(Environment.ProcessorCount / 2, 1, 4)}", $"--output-filename={output}",
            // Start the single positional argument with whitespace so an utterance starting with -- is still speech.
            " " + text
        })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("The local speech worker could not start.");
        try
        {
            await Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, token), process.WaitForExitAsync(token)).ConfigureAwait(false);
            if (process.ExitCode != 0 || !File.Exists(output))
                throw new IOException("The local voice could not synthesize this text.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
