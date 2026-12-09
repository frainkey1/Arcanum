using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Arcanum.LocalServices;

public sealed record RuntimeBenchmarkResult(DateTimeOffset MeasuredAt, ComputeBackend Backend, string RuntimeVersion,
    string Device, string Quantization, int ContextTokens, int PromptTokens, double PromptTokensPerSecond,
    int GeneratedTokens, double GenerationTokensPerSecond, double StartupSeconds, double FirstTokenSeconds)
{
    public string ToCsv()
    {
        static string Text(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        var data = string.Join(",", Text(MeasuredAt.ToString("O")), Backend, Text(RuntimeVersion), Text(Device),
            Text(Quantization), ContextTokens, PromptTokens, PromptTokensPerSecond.ToString("F3", CultureInfo.InvariantCulture),
            GeneratedTokens, GenerationTokensPerSecond.ToString("F3", CultureInfo.InvariantCulture),
            StartupSeconds.ToString("F3", CultureInfo.InvariantCulture),
            FirstTokenSeconds.ToString("F3", CultureInfo.InvariantCulture));
        return "measured_at,backend,runtime_version,device,quantization,context_tokens,prompt_tokens,prompt_tokens_per_second,"
            + "generated_tokens,generation_tokens_per_second,startup_seconds,first_token_seconds\n" + data + "\n";
    }
}

public static partial class RuntimeBenchmark
{
    private const int OutputTokens = 64;
    private static readonly string Prompt = string.Concat(Enumerable.Repeat(
        "The town library keeps a register of books, maps, and letters from residents. Volunteers record each item with a date, " +
        "a short description, and a shelf location. Readers can ask to see a copy without moving the original. ", 12))
        + "\nContinue with a short example entry from the register.";

    public static async Task<RuntimeBenchmarkResult> MeasureAsync(string runtimeRoot, string modelPath,
        ComputeBackend backend, string version, string? vulkanDevice, CancellationToken token, int? cpuThreads = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var timer = Stopwatch.StartNew();
            await using var worker = await LlamaWorker.StartAsync(runtimeRoot, modelPath, backend, deadline.Token,
                backend == ComputeBackend.Vulkan ? vulkanDevice : null, cpuThreads: cpuThreads).ConfigureAwait(false);
            var startup = timer.Elapsed.TotalSeconds;
            var logs = worker.ReadStartupLog();
            var device = backend == ComputeBackend.Cpu ? GetCpu() : ReadField(logs, VulkanDevice());
            if (backend == ComputeBackend.Vulkan &&
                (device is null || !logs.Any(line => GpuOffload().IsMatch(line))))
                throw new InvalidOperationException("The Vulkan worker did not report an active Vulkan device with GPU offload.");

            var properties = await worker.ReadBenchmarkPropertiesAsync(deadline.Token).ConfigureAwait(false);
            var quantization = SafeField(properties.Quantization) ?? ReadField(logs, ModelFileType()) ?? "Unavailable";
            var runtimeVersion = SafeField(properties.Build) ?? SafeField(version) ?? "Unavailable";
            var measured = await worker.MeasureFixedCompletionAsync(Prompt, OutputTokens, deadline.Token).ConfigureAwait(false);
            return new(DateTimeOffset.UtcNow, backend, runtimeVersion, device ?? "Unavailable", quantization, 4096,
                measured.PromptTokens, measured.PromptRate, measured.GeneratedTokens, measured.GenerationRate, startup, measured.FirstTokenSeconds);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The fixed local benchmark did not complete within three minutes.");
        }
    }

    private static string GetCpu()
    {
        using var processor = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return SafeField(processor?.GetValue("ProcessorNameString") as string) ?? "CPU";
    }

    private static string? ReadField(IReadOnlyList<string> lines, Regex pattern) => lines
        .Select(line => pattern.Match(line)).Where(match => match.Success).Select(match => SafeField(match.Groups[1].Value))
        .FirstOrDefault(value => value is not null);

    private static string? SafeField(string? value)
    {
        value = value?.Trim();
        return value is not null && MetadataField().IsMatch(value) ? value : null;
    }

    [GeneratedRegex(@"using device (Vulkan\d+ \(.{1,110}?\))(?=\s*[-–]|\s*$)", RegexOptions.CultureInvariant)]
    private static partial Regex VulkanDevice();
    [GeneratedRegex(@"offloaded [1-9]\d*/\d+ layers", RegexOptions.CultureInvariant)]
    private static partial Regex GpuOffload();
    [GeneratedRegex(@"(?:file type|model ftype)\s*=\s*(.+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ModelFileType();
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9 ._+()@-]{0,119}$", RegexOptions.CultureInvariant)]
    private static partial Regex MetadataField();
}
