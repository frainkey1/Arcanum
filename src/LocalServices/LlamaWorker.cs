using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Arcanum.Core;
using Arcanum.ToolHost;

namespace Arcanum.LocalServices;

public enum ComputeBackend { Cpu, Vulkan }
public enum WorkerPerformanceProfile { ResourceSaver, Balanced, Performance }
public enum WorkerLogLevel { Info, Warning, Debug }

public sealed partial class LlamaWorker : IChatEngine, IAsyncDisposable
{
    private readonly Process process;
    private readonly WindowsJob job;
    private readonly HttpClient client;
    private readonly string alias;
    private readonly ConcurrentQueue<string> loadLog;
    private readonly bool useBonsaiReasoningBudgets;
    private bool disposed;

    private LlamaWorker(Process process, WindowsJob job, HttpClient client, string alias,
        string modelPath, ComputeBackend backend, string? device, int threads, ConcurrentQueue<string> loadLog,
        bool vision, int contextSize, bool supportsReasoningEffort, bool useBonsaiReasoningBudgets)
    {
        this.process = process;
        this.job = job;
        this.client = client;
        this.alias = alias;
        this.loadLog = loadLog;
        this.useBonsaiReasoningBudgets = useBonsaiReasoningBudgets;
        ModelPath = modelPath;
        Model = Path.GetFileName(modelPath);
        ModelKey = KeyForModelPath(modelPath);
        Backend = backend;
        Device = device;
        Threads = threads;
        CanUseVision = vision;
        ContextSize = contextSize;
        SupportsReasoningEffort = supportsReasoningEffort;
    }

    public string Model { get; }
    public string ModelKey { get; }

    public static string KeyForModelPath(string path) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
    public bool CanUseVision { get; }
    public bool SupportsReasoningEffort { get; }
    public int ContextSize { get; private set; }
    public string ModelPath { get; }
    public ComputeBackend Backend { get; }
    public string? Device { get; }
    public int Threads { get; }
    public int ProcessId => process.Id;
    public bool IsAlive => !disposed && !process.HasExited;
    public GenerationStatistics? LastStatistics { get; private set; }
    public IReadOnlyList<string> ReadStartupLog() => loadLog.ToArray();

    public static async Task<LlamaWorker> StartAsync(string runtimeRoot, string modelPath, ComputeBackend backend,
        CancellationToken cancellationToken, string? device = null,
        WorkerPerformanceProfile performance = WorkerPerformanceProfile.Balanced, WorkerLogLevel logLevel = WorkerLogLevel.Info,
        int? cpuThreads = null, string? projectorPath = null, ModelLoadDefaults? modelDefaults = null)
    {
        var file = Path.GetFullPath(modelPath);
        await ValidateGgufAsync(file, cancellationToken).ConfigureAwait(false);
        var projector = projectorPath is null ? null : Path.GetFullPath(projectorPath);
        if (projector is not null)
        {
            if (string.Equals(file, projector, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose a separate matching vision projector GGUF.");
            await ValidateGgufAsync(projector, cancellationToken).ConfigureAwait(false);
        }
        var directory = Path.Combine(Path.GetFullPath(runtimeRoot), backend switch
        {
            ComputeBackend.Cpu => "cpu",
            ComputeBackend.Vulkan => "vulkan",
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        });
        var executable = Path.Combine(directory, "llama-server.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException($"The {backend} worker is missing. Run Prepare-Runtime.ps1 to install it.");
        if (device is not null && (backend != ComputeBackend.Vulkan || !IsVulkanDeviceName(device)))
            throw new ArgumentException("Choose a Vulkan device identifier reported by the installed worker.", nameof(device));

        var selectedDevice = backend == ComputeBackend.Vulkan ? device ?? "Vulkan0" : null;
        var contextSize = projector is null ? 4096 : 8192;
        var defaults = modelDefaults?.Normalize();
        var useNativeFit = defaults is not null && defaults.Guardrail != ModelLoadGuardrail.Off && selectedDevice is not null;
        var supportsReasoningEffort = false;
        var useBonsaiReasoningBudgets = false;
        if (defaults is not null)
        {
            var info = await Task.Run(() => ModelLibrary.Inspect(file, cancellationToken), cancellationToken).ConfigureAwait(false);
            supportsReasoningEffort = projector is null && info.SupportsReasoningEffort;
            useBonsaiReasoningBudgets = supportsReasoningEffort && UsesBonsaiReasoningBudgets(info);
            long? gpuBytes = null;
            if (useNativeFit)
            {
                var adapters = await VulkanAdapter.DetectAsync(runtimeRoot, cancellationToken).ConfigureAwait(false);
                gpuBytes = adapters?.FirstOrDefault(adapter => adapter.Id == selectedDevice)?.FreeMiB * (1024L * 1024);
            }
            contextSize = defaults.ChooseContext(info, projector is null ? 0 : new FileInfo(projector).Length,
                ModelLoadDefaults.AvailableRam(), gpuBytes, vision: projector is not null);
        }

        var port = GetLoopbackPort();
        var apiKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var alias = $"local-{Guid.NewGuid():N}";
        var psi = CreateStartInfo(directory);
        psi.Environment["LLAMA_API_KEY"] = apiKey;
        var threads = GetThreadCount(performance, cpuThreads);
        var verbosity = logLevel switch
        {
            WorkerLogLevel.Warning => "3",
            WorkerLogLevel.Debug => "5",
            _ => "4"
        };
        string[] args =
        [
            "--offline", "--host", "127.0.0.1", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--no-webui", "--no-agent", "--model", file, "--alias", alias, "--log-verbosity", verbosity,
            "--ctx-size", contextSize.ToString(System.Globalization.CultureInfo.InvariantCulture), "--reasoning-budget", "512", "--parallel", "1",
            "--threads", threads.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--n-gpu-layers", backend == ComputeBackend.Cpu ? "0" : useNativeFit ? "auto" : "99",
            "--device", selectedDevice ?? "none"
        ];
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (useNativeFit && defaults is not null)
        {
            psi.ArgumentList.Add("--fit");
            psi.ArgumentList.Add("on");
            psi.ArgumentList.Add("--fit-target");
            psi.ArgumentList.Add(defaults.GpuMarginMiB.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else if (defaults?.Guardrail == ModelLoadGuardrail.Off)
        {
            psi.ArgumentList.Add("--fit");
            psi.ArgumentList.Add("off");
        }
        if (projector is not null)
        {
            psi.ArgumentList.Add("--mmproj");
            psi.ArgumentList.Add(projector);
            if (backend == ComputeBackend.Cpu)
                psi.ArgumentList.Add("--no-mmproj-offload");
        }

        var output = new ConcurrentQueue<string>();
        var ready = false;
        var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, entry) => Record(entry.Data);
        process.ErrorDataReceived += (_, entry) => Record(entry.Data);
        var job = new WindowsJob();
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        var worker = new LlamaWorker(process, job, client, alias, file, backend, selectedDevice, threads, output,
            projector is not null, contextSize, supportsReasoningEffort, useBonsaiReasoningBudgets);
        var started = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started)
                throw new InvalidOperationException("Windows did not start llama.cpp.");
            job.Own(process);
            if (performance == WorkerPerformanceProfile.ResourceSaver)
            {
                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await worker.WaitForReadinessAsync(cancellationToken).ConfigureAwait(false);
            if (defaults is not null)
                await worker.VerifyContextAsync(defaults.MinimumContext, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref ready, true);
            return worker;
        }
        catch
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }

            await worker.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        void Record(string? line)
        {
            if (string.IsNullOrWhiteSpace(line) || Volatile.Read(ref ready))
                return;
            var safeLine = line.Replace(file, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase)
                .Replace(apiKey, "[redacted]", StringComparison.OrdinalIgnoreCase);
            if (projector is not null)
                safeLine = safeLine.Replace(projector, Path.GetFileName(projector), StringComparison.OrdinalIgnoreCase);
            output.Enqueue(safeLine);
            while (output.Count > 160)
                output.TryDequeue(out _);
        }
    }

    public IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages, CancellationToken cancellationToken) =>
        StreamAsync(messages, 2048, cancellationToken);

    public IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages, int maxTokens,
        CancellationToken cancellationToken) =>
        StreamCompletionAsync(WireMessages(messages).ToArray(), maxTokens, cancellationToken);

    public IAsyncEnumerable<string> StreamTemporaryAsync(IReadOnlyList<PromptMessage> messages, CancellationToken cancellationToken) =>
        StreamCompletionAsync(WireMessages(messages).ToArray(), 2048, cancellationToken, cachePrompt: false);

    public IAsyncEnumerable<string> StreamStructuredAsync(IReadOnlyList<PromptMessage> messages, int maxTokens,
        JsonElement schema, CancellationToken cancellationToken, double? temperature = null) =>
        StreamCompletionAsync(WireMessages(messages).ToArray(), maxTokens, cancellationToken, schema, temperature);

    private async IAsyncEnumerable<string> StreamCompletionAsync(object[] messages, int maxTokens,
        [EnumeratorCancellation] CancellationToken cancellationToken, JsonElement? schema = null, double? temperature = null,
        bool cachePrompt = true, ReasoningEffort effort = DefaultReasoningEffort)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        LastStatistics = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var requestBody = new Dictionary<string, object>
        {
            ["model"] = alias, ["stream"] = true, ["max_tokens"] = Math.Clamp(maxTokens, 1, 2048),
            ["messages"] = messages
        };
        if (!cachePrompt)
            requestBody["cache_prompt"] = false;
        if (temperature is { } samplingTemperature)
            requestBody["temperature"] = samplingTemperature;
        if (schema is { } outputSchema)
        {
            requestBody["response_format"] = new { type = "json_object", schema = outputSchema };
            requestBody["chat_template_kwargs"] = new { enable_thinking = false };
        }
        else
            ApplyReasoningEffort(requestBody, effort, useBonsaiReasoningBudgets);
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
        {
            Content = JsonContent.Create(requestBody)
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The local model rejected the request (HTTP {(int)response.StatusCode}).");
        await using var responseStream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
        using var lines = new StreamReader(responseStream);
        var limitReached = false;
        while (await lines.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var payload = line[5..].TrimStart();
            if (payload == "[DONE]")
            {
                if (limitReached)
                    throw new ReplyLimitException();
                yield break;
            }
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement.TryGetProperty("error", out _))
                throw new InvalidOperationException("The local model stopped with a generation error.");
            if (json.RootElement.TryGetProperty("timings", out var timings) &&
                timings.TryGetProperty("predicted_n", out var count) && count.TryGetInt32(out var tokens) &&
                timings.TryGetProperty("predicted_per_second", out var speed) && speed.TryGetDouble(out var tokensPerSecond))
                LastStatistics = new(tokens, tokensPerSecond);
            if (!json.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                continue;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var finishReason) &&
                finishReason.ValueKind == JsonValueKind.String && finishReason.GetString() == "length")
                limitReached = true;
            if (choice.TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String &&
                content.GetString() is { Length: > 0 } fragment)
                yield return fragment;
        }

        throw new EndOfStreamException("The local worker disconnected before finishing its reply.");
    }

    public async Task<int> CountContextTokensAsync(IReadOnlyList<PromptMessage> messages, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var templateResponse = await client.PostAsJsonAsync("apply-template", new
        {
            messages = WireMessages(messages).ToArray()
        }, token).ConfigureAwait(false);
        templateResponse.EnsureSuccessStatusCode();
        using var template = await templateResponse.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token)
            .ConfigureAwait(false) ?? throw new InvalidDataException("The model template response was empty.");
        if (!template.RootElement.TryGetProperty("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("The model template returned an invalid prompt.");

        using var tokenResponse = await client.PostAsJsonAsync("tokenize", new
        {
            content = prompt.GetString(), add_special = true, parse_special = true
        }, token).ConfigureAwait(false);
        tokenResponse.EnsureSuccessStatusCode();
        using var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token)
            .ConfigureAwait(false) ?? throw new InvalidDataException("The tokenizer response was empty.");
        if (!tokens.RootElement.TryGetProperty("tokens", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The tokenizer returned invalid token IDs.");
        return values.GetArrayLength();
    }

    private static IEnumerable<object> WireMessages(IReadOnlyList<PromptMessage> messages) =>
        messages.Select(message => new
        {
            role = message.Role switch
            {
                ChatRole.User => "user",
                ChatRole.Assistant => "assistant",
                ChatRole.System => "system",
                _ => throw new ArgumentOutOfRangeException(nameof(messages), message.Role, "Unknown prompt role.")
            },
            content = message.Text
        });

    private async Task VerifyContextAsync(int minimum, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await client.GetAsync("props", deadline.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false),
            cancellationToken: deadline.Token).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("default_generation_settings", out var settings) ||
            !settings.TryGetProperty("n_ctx", out var context) || !context.TryGetInt32(out var size))
            throw new InvalidOperationException("llama.cpp did not report the loaded context size.");
        if (size < minimum)
            throw new InvalidOperationException($"llama.cpp loaded {size:N0} tokens, below the {minimum:N0}-token minimum in Model Defaults.");
        ContextSize = size;
    }

    private async Task WaitForReadinessAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new InvalidOperationException($"The {Backend} worker exited while loading (code {process.ExitCode}).");

                try
                {
                    using var requestLimit = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
                    requestLimit.CancelAfter(TimeSpan.FromSeconds(2));
                    using var health = await client.GetAsync("health", requestLimit.Token).ConfigureAwait(false);
                    if (health.StatusCode == HttpStatusCode.OK)
                    {
                        using var models = await client.GetAsync("v1/models", requestLimit.Token).ConfigureAwait(false);
                        if (models.IsSuccessStatusCode)
                        {
                            using var document = await JsonDocument.ParseAsync(
                                await models.Content.ReadAsStreamAsync(requestLimit.Token).ConfigureAwait(false),
                                cancellationToken: requestLimit.Token).ConfigureAwait(false);
                            if (document.RootElement.TryGetProperty("data", out var data) &&
                                data.EnumerateArray().Any(item => item.TryGetProperty("id", out var id) && id.GetString() == alias))
                                return;
                        }
                    }
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!limit.IsCancellationRequested) { }

                await Task.Delay(150, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {Backend} worker did not finish loading within two minutes.");
        }
    }

    private static async Task ValidateGgufAsync(string file, CancellationToken cancellationToken)
    {
        if (!string.Equals(Path.GetExtension(file), ".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a .gguf model file.");
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var header = new byte[4];
        if (await stream.ReadAtLeastAsync(header, header.Length, false, cancellationToken).ConfigureAwait(false) != header.Length ||
            !header.AsSpan().SequenceEqual("GGUF"u8))
            throw new InvalidDataException("The selected file does not have a GGUF header.");
    }

    public static int GetThreadCount(WorkerPerformanceProfile performance, int? cpuThreads)
    {
        var processorCount = Environment.ProcessorCount;
        return cpuThreads is { } count ? Math.Clamp(count, 1, processorCount) : performance switch
        {
            WorkerPerformanceProfile.ResourceSaver => Math.Max(1, Math.Min(processorCount / 4, 3)),
            WorkerPerformanceProfile.Performance => Math.Min(processorCount, 16),
            _ => Math.Clamp(processorCount / 2, 1, 8)
        };
    }

    internal static ProcessStartInfo CreateStartInfo(string directory)
    {
        var start = new ProcessStartInfo(Path.Combine(directory, "llama-server.exe"))
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var name in start.Environment.Keys.Where(name =>
            name.StartsWith("LLAMA_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("GGML_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("HF_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        return start;
    }

    private static bool IsVulkanDeviceName(string name) =>
        name.StartsWith("Vulkan", StringComparison.Ordinal) && name.Length > 6 && name[6..].All(char.IsAsciiDigit);

    private static int GetLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        client.Dispose();
        job.Dispose();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { }
        finally
        {
            process.Dispose();
        }
    }
}

public sealed record GenerationStatistics(int OutputTokens, double OutputTokensPerSecond);
