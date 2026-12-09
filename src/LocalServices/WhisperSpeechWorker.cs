using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arcanum.ToolHost;

namespace Arcanum.LocalServices;

public static class WhisperSpeechWorker
{
    public const string PackVersion = "v1.8.2";
    public const long MaxInputBytes = 48L * 1024 * 1024;

    private static readonly IReadOnlyDictionary<string, string> WorkerHashes = new Dictionary<string, string>
    {
        ["whisper-cli.exe"] = "DC1648751878E91ACB5CFAA69BD85CFF64EDE44497A108844AD9D4F106CB14E8",
        ["whisper.dll"] = "4155EDB6868810B56423CB0089FEE85F4E8739FB86053B269F4E7C6350EC61FF",
        ["ggml-base.dll"] = "3EEFA9A256A7EF4774EC07D553CCECB771498A92000D0DB7AB3443D79B795E86",
        ["ggml-cpu.dll"] = "91240F9A352783312430E3B5D816621675AFD2DFB9DF28161BEA235C4B7F1CE3",
        ["ggml.dll"] = "4F681CCA3014879E623B9B44F69B0864A9DDD530C32CE05C106105F4EEC0897A"
    };

    private static readonly HashSet<string> LanguageCodes = new(StringComparer.Ordinal)
        { "auto", "en", "es", "fr", "de", "it", "pt", "zh", "ja", "ko" };

    public static bool HasModel(string pack, string language) =>
        File.Exists(Path.Combine(pack, language == "en" ? "ggml-base.en.bin" : "ggml-base.bin")) ||
        (language == "en" && File.Exists(Path.Combine(pack, "ggml-base.bin")));

    public static async Task<SpeechTranscript> TranscribeAsync(
        string packRoot, string language, Stream input, CancellationToken token, IProgress<GenerationProgress>? progress = null)
    {
        packRoot = Path.GetFullPath(packRoot);
        if (!LanguageCodes.Contains(language))
            throw new ArgumentException("Choose a supported speech language.", nameof(language));
        if (input.Length is <= 0 or > MaxInputBytes)
            throw new InvalidDataException("Choose an audio recording between 1 byte and 48 MB.");

        if (!Directory.Exists(packRoot) || !File.Exists(Path.Combine(packRoot, "whisper-cli.exe")))
            throw new FileNotFoundException($"Install or select the verified Whisper {PackVersion} pack in Settings → Devices.");

        var model = language == "en" && File.Exists(Path.Combine(packRoot, "ggml-base.en.bin"))
            ? "ggml-base.en.bin"
            : "ggml-base.bin";
        var modelHash = model == "ggml-base.en.bin"
            ? "A03779C86DF3323075F5E796CB2CE5029F00EC8869EEE3FDFB897AFE36C6D002"
            : "60ED5BC3DD14EEA856493D334349B405782DDCAF0028D4B5DF4088345FBA2EFE";
        if (!File.Exists(Path.Combine(packRoot, model)))
            throw new FileNotFoundException($"The selected speech language needs a verified {model} in the speech pack.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var lockedFiles = new List<FileStream>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(packRoot, "*.dll"))
            {
                if (!WorkerHashes.ContainsKey(Path.GetFileName(file).ToLowerInvariant()))
                    throw new InvalidDataException("The speech pack contains an unexpected DLL. Prepare a clean, verified pack.");
            }

            foreach (var (filename, hash) in WorkerHashes.Append(new KeyValuePair<string, string>(model, modelHash)))
            {
                var path = Path.Combine(packRoot, filename);
                if (!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"The speech pack needs an ordinary, verified {filename} file.");

                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, useAsync: true);
                lockedFiles.Add(stream);
                if (!Convert.ToHexString(await SHA256.HashDataAsync(stream, deadline.Token).ConfigureAwait(false))
                    .Equals(hash, StringComparison.Ordinal))
                    throw new InvalidDataException($"The speech pack could not verify {filename}. Prepare a fresh copy.");
            }

            var scratch = Directory.CreateTempSubdirectory("Arcanum-Speech-");
            var outputBase = Path.Combine(scratch.FullName, "transcript");
            try
            {
                return await RunAsync(packRoot, language, model, input, outputBase, deadline.Token, progress).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    File.Delete(outputBase + ".json");
                    scratch.Delete();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Trace.WriteLine("Temporary speech transcript cleanup failed.");
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Transcription took too long. Try a shorter recording.");
        }
        finally
        {
            foreach (var file in lockedFiles)
                await file.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<SpeechTranscript> RunAsync(
        string packRoot, string language, string model, Stream input, string outputBase, CancellationToken token,
        IProgress<GenerationProgress>? progress)
    {
        var start = new ProcessStartInfo(Path.Combine(packRoot, "whisper-cli.exe"))
        {
            WorkingDirectory = packRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["PATH"] = Environment.SystemDirectory;
        foreach (var arg in new[] { "-m", model, "-f", "-", "-l", language, "-ng", "-t", "4", "-oj", "-of", outputBase })
            start.ArgumentList.Add(arg);
        if (progress is not null)
            start.ArgumentList.Add("-pp");

        token.ThrowIfCancellationRequested();
        using var job = new WindowsJob();
        using var worker = Process.Start(start) ?? throw new IOException("Windows could not start the speech worker.");
        try
        {
            job.Own(worker);
        }
        catch (Win32Exception)
        {
            if (!worker.HasExited)
                worker.Kill(entireProcessTree: true);
            throw;
        }

        var stdout = worker.StandardOutput.ReadToEndAsync(token);
        var stderr = progress is null ? worker.StandardError.ReadToEndAsync(token) : ReadProgressAsync(worker.StandardError, progress, token);
        try
        {
            await input.CopyToAsync(worker.StandardInput.BaseStream, token).ConfigureAwait(false);
            worker.StandardInput.Close();
            await worker.WaitForExitAsync(token).ConfigureAwait(false);
            await stdout.ConfigureAwait(false);
            var diagnostics = await stderr.ConfigureAwait(false);
            if (worker.ExitCode != 0 || !diagnostics.Contains("main: processing", StringComparison.Ordinal))
                throw new InvalidDataException("Whisper could not decode this recording. Try a supported WAV, MP3, FLAC, or Ogg Vorbis file.");
            var outputPath = outputBase + ".json";
            if (!File.Exists(outputPath))
                throw new InvalidDataException("Whisper could not write the transcript to the Windows temporary folder.");
            var output = await File.ReadAllTextAsync(outputPath, token).ConfigureAwait(false);
            try
            {
                var transcript = SpeechTranscript.Parse(output);
                progress?.Report(new("Transcribed", 1));
                return transcript;
            }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new InvalidDataException("Whisper did not return a readable timestamped transcript.", error);
            }
        }
        catch (IOException) when (worker.HasExited)
        {
            throw new IOException("Whisper stopped before it could read the recording. Check the speech pack and audio format.");
        }
        finally
        {
            if (!worker.HasExited)
            {
                job.Dispose();
                await worker.WaitForExitAsync().ConfigureAwait(false);
            }

            try
            {
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Receive completion of the cancelled pipe readers before disposing the worker.
            }
        }
    }

    private static async Task<string> ReadProgressAsync(StreamReader reader, IProgress<GenerationProgress> progress, CancellationToken token)
    {
        const string prefix = "whisper_print_progress_callback: progress =";
        var processing = "";
        var last = 0;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (line.Contains("main: processing", StringComparison.Ordinal))
                processing = line;
            if (line.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(line.AsSpan(prefix.Length).Trim().TrimEnd('%'), out var value) &&
                value > last && value is < 100)
            {
                last = value;
                progress.Report(new("Transcribing audio", value / 100d));
            }
        }
        return processing;
    }
}



