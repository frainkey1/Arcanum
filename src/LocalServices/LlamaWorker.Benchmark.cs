using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed partial class LlamaWorker
{
    internal async Task<(string? Build, string? Quantization)> ReadBenchmarkPropertiesAsync(CancellationToken token)
    {
        using var response = await client.GetAsync("props", token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (null, null);
        using var properties = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false));
        return (ReadText("build_info"), ReadText("model_ftype"));

        string? ReadText(string property) => properties.RootElement.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal async Task<(int PromptTokens, double PromptRate, int GeneratedTokens, double GenerationRate, double FirstTokenSeconds)>
        MeasureFixedCompletionAsync(string prompt, int expectedOutputTokens, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var request = new HttpRequestMessage(HttpMethod.Post, "completion")
        {
            Content = JsonContent.Create(new
            {
                prompt,
                n_predict = expectedOutputTokens,
                cache_prompt = false,
                ignore_eos = true,
                temperature = 0,
                seed = 1729,
                stream = true
            })
        };
        var clock = Stopwatch.StartNew();
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The local benchmark was rejected (HTTP {(int)response.StatusCode}).");

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        double? firstTokenSeconds = null;
        while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var payload = line[5..].Trim();
            if (payload == "[DONE]")
                break;
            using var document = JsonDocument.Parse(payload);
            var chunk = document.RootElement;
            if (chunk.TryGetProperty("error", out _))
                throw new InvalidOperationException("The local worker reported a generation error during the benchmark.");
            if (firstTokenSeconds is null && chunk.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 })
                firstTokenSeconds = clock.Elapsed.TotalSeconds;

            if (chunk.TryGetProperty("stop", out var stop) && stop.ValueKind == JsonValueKind.True &&
                chunk.TryGetProperty("timings", out var timings) && firstTokenSeconds is > 0)
                return ReadBenchmarkTimings(timings, expectedOutputTokens, firstTokenSeconds.Value);
        }

        throw new InvalidDataException("The local worker did not stream text and final benchmark timings.");
    }

    private static (int PromptTokens, double PromptRate, int GeneratedTokens, double GenerationRate, double FirstTokenSeconds)
        ReadBenchmarkTimings(JsonElement timings, int expectedOutputTokens, double firstTokenSeconds)
    {
        if (!timings.TryGetProperty("prompt_n", out var promptCount) || !promptCount.TryGetInt32(out var promptTokens) ||
            !timings.TryGetProperty("predicted_n", out var outputCount) || !outputCount.TryGetInt32(out var outputTokens) ||
            !timings.TryGetProperty("prompt_per_second", out var promptRate) || !promptRate.TryGetDouble(out var pp) ||
            !timings.TryGetProperty("predicted_per_second", out var generationRate) || !generationRate.TryGetDouble(out var tg) ||
            promptTokens <= 0 || outputTokens != expectedOutputTokens || !double.IsFinite(pp) || pp <= 0 ||
            !double.IsFinite(tg) || tg <= 0)
            throw new InvalidDataException("The worker did not report a completed fixed-workload benchmark.");

        return (promptTokens, pp, outputTokens, tg, firstTokenSeconds);
    }
}
