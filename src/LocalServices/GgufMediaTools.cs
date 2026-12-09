using System.Globalization;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public static partial class GgufMediaTools
{
    public static IReadOnlyList<string> OutputFormats { get; } =
        Array.AsReadOnly(new[] { "Q4_K_M", "Q5_K_M", "Q6_K", "Q8_0", "F16", "BF16", "F32" });

    public static bool IsFloatingPoint(string format) => format is "F16" or "BF16" or "F32";

    public static LocalModelFile InspectBlob(string path, CancellationToken token) =>
        ModelLibrary.InspectGgufContainer(path, token);

    public static async Task ExportBlobAsync(string blob, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var source = new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 128 * 1024, useAsync: true);
        var model = InspectBlob(blob, token);
        if (model.State != LocalModelState.Available)
            throw new InvalidDataException($"This blob does not contain a readable GGUF. {model.StatusDetail}");

        await WriteOutputAsync(output, async staged =>
        {
            await using var destination = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 128 * 1024, useAsync: true);
            await source.CopyToAsync(destination, token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    public static async Task ChangePrecisionAsync(string quantizer, string input, string output, string format,
        bool allowRequantize, CancellationToken token, IProgress<GenerationProgress>? progress = null)
    {
        if (!OutputFormats.Contains(format, StringComparer.Ordinal))
            throw new ArgumentException("Choose one of the available GGUF output formats.", nameof(format));
        if (!File.Exists(quantizer))
            throw new FileNotFoundException("The bundled CPU quantizer is missing. Reinstall Arcanum with its CPU runtime.");
        token.ThrowIfCancellationRequested();
        await using var sourceLock = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
        var source = ModelLibrary.Inspect(input, token);
        if (source.State != LocalModelState.Available)
            throw new InvalidDataException(source.StatusDetail);
        var dequantizing = IsFloatingPoint(format);
        if (!dequantizing && !IsFloatingPoint(source.Quantization) && !allowRequantize)
            throw new InvalidOperationException("Enable requantization to change a model that is already quantized.");

        var label = dequantizing ? "Converting precision" : "Quantizing model";
        await WriteOutputAsync(output, async staged =>
        {
            var arguments = new List<string>();
            if (dequantizing || allowRequantize)
                arguments.Add("--allow-requantize");
            arguments.AddRange(["--max-buffer-size", "256", Path.GetFullPath(input), staged, format]);

            string? lastError = null;
            var lastPercent = -1;
            progress?.Report(new(label + "…"));
            var result = await VisionMediaDecoder.RunAsync(quantizer, arguments, 0, token,
                timeout: Timeout.InfiniteTimeSpan, onOutputLine: _ => { }, onErrorLine: HandleWorkerLine)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new InvalidDataException($"The GGUF converter exited with code {result.ExitCode}. {lastError}".TrimEnd());
            var converted = ModelLibrary.Inspect(staged, token);
            if (converted.State != LocalModelState.Available || converted.Quantization != format)
                throw new InvalidDataException("The converter did not write a complete GGUF with the requested precision.");

            void HandleWorkerLine(string line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;
                lastError = line.Length > 400 ? line[^400..].Trim() : line.Trim();
                var counter = TensorCounter().Match(line);
                if (!counter.Success ||
                    !int.TryParse(counter.Groups[1].Value, CultureInfo.InvariantCulture, out var current) ||
                    !int.TryParse(counter.Groups[2].Value, CultureInfo.InvariantCulture, out var total) ||
                    total <= 0 || current < 0 || current > total)
                    return;
                var percentage = (int)(100.0 * current / total);
                if (percentage == lastPercent)
                    return;
                lastPercent = percentage;
                progress?.Report(new(label, percentage));
            }
        }, token).ConfigureAwait(false);
    }

    private static async Task WriteOutputAsync(string path, Func<string, Task> write, CancellationToken token)
    {
        var output = Path.GetFullPath(path);
        if (!Path.GetExtension(output).Equals(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Save the output with a .gguf extension.");
        if (Path.Exists(output))
            throw new IOException("Choose a new filename. The destination already exists.");

        var staged = Path.Combine(Path.GetDirectoryName(output)!, $".arcanum-{Guid.NewGuid():N}.gguf");
        try
        {
            await write(staged).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(staged, output);
        }
        finally
        {
            try { File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex(@"^\[\s*(\d+)\s*/\s*(\d+)\]")]
    private static partial Regex TensorCounter();
}
