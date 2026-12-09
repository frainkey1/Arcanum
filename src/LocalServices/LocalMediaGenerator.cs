using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Arcanum.ToolHost;

namespace Arcanum.LocalServices;

public enum MediaGenerationMode
{
    TextToImage,
    ImageToImage,
    TextToVideo
}

public sealed record MediaGenerationPack(
    string Worker = "",
    string ImageCheckpoint = "",
    string WanCheckpoint = "",
    string WanEncoder = "",
    string WanVae = "",
    string VideoEncoder = "");

public sealed record ZImageTurboRecipe(string Transformer, string TextEncoder, string Vae);

public sealed record MediaGenerationRequest(
    MediaGenerationMode Mode, string Prompt, MediaGenerationPack Pack, string? SourceImage = null,
    MediaGenerationScope Scope = default, ZImageTurboRecipe? ZImageTurbo = null);

public readonly record struct MediaGenerationScope(Guid? ConversationId, Guid? MessageId);

public sealed record MediaGenerationResult(string Path, MediaGenerationMode Mode, MediaGenerationScope Scope = default,
    DateTimeOffset CompletedAt = default);

public sealed partial class LocalMediaGenerator(string dataDirectory, Func<CancellationToken, Task<IDisposable>> reserveRuntime)
{
    public async Task<MediaGenerationResult> GenerateAsync(MediaGenerationRequest request, CancellationToken cancellation,
        IProgress<GenerationProgress>? progress = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var pack = request.Pack;
        if (!Enum.IsDefined(request.Mode))
            throw new InvalidOperationException("Choose a supported generation mode.");
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 2000)
            throw new InvalidOperationException("Enter a prompt of 1–2,000 characters.");
        var zImageTurbo = request.ZImageTurbo;
        if (zImageTurbo is not null && (request.Mode != MediaGenerationMode.TextToImage || request.SourceImage is not null))
            throw new InvalidOperationException("Z-Image-Turbo supports text-to-image requests only.");

        var worker = RequireFile(pack.Worker, "the Vulkan sd-cli.exe executable", ".exe");
        var isVideo = request.Mode == MediaGenerationMode.TextToVideo;
        var generationStatus = "Generating a 512 × 512 image on Vulkan…";
        var diffusionArguments = new List<string>();
        string? encoder = null;
        if (isVideo)
        {
            generationStatus = "Generating 33 frames on Vulkan…";
            diffusionArguments.AddRange([
                "-M", "vid_gen",
                "--diffusion-model", RequireWeights(pack.WanCheckpoint, ModelAssignment.WanCheckpoint),
                "--t5xxl", RequireWeights(pack.WanEncoder, ModelAssignment.WanEncoder),
                "--vae", RequireWeights(pack.WanVae, ModelAssignment.WanVae),
                "--backend", "te=cpu,diffusion=vulkan0,vae=vulkan0", "--vae-tiling",
                "--cfg-scale", "6", "--sampling-method", "euler", "--flow-shift", "3",
                "-W", "832", "-H", "480", "--steps", "20", "--video-frames", "33", "--fps", "16"
            ]);
            encoder = RequireFile(pack.VideoEncoder, "the FFmpeg executable", ".exe");
        }
        else if (zImageTurbo is not null)
        {
            generationStatus = "Generating a 1024 × 1024 image with Z-Image-Turbo…";
            diffusionArguments.AddRange([
                "-M", "img_gen",
                "--diffusion-model", RequireWeights(zImageTurbo.Transformer, ModelAssignment.ZImageTransformer),
                "--llm", RequireWeights(zImageTurbo.TextEncoder, ModelAssignment.ZImageEncoder),
                "--vae", RequireWeights(zImageTurbo.Vae, ModelAssignment.ZImageVae),
                "--backend", "te=vulkan0,diffusion=vulkan0,vae=vulkan0", "--flash-attn", "auto,diffusion=on",
                "--vae-tiling",
                "-W", "1024", "-H", "1024", "--steps", "8", "--cfg-scale", "1",
                "--sampling-method", "euler", "--scheduler", "discrete"
            ]);
        }
        else
        {
            diffusionArguments.AddRange([
                "-M", "img_gen",
                "-m", RequireWeights(pack.ImageCheckpoint, ModelAssignment.StableDiffusion),
                "--backend", "te=cpu,diffusion=vulkan0,vae=vulkan0",
                "-W", "512", "-H", "512", "--steps", "20", "--cfg-scale", "7", "--sampling-method", "euler"
            ]);
            if (request.Mode == MediaGenerationMode.ImageToImage)
            {
                var image = RequireFile(request.SourceImage, "a source image", ".png", ".jpg", ".jpeg");
                if (new FileInfo(image).Length > 32 * 1024 * 1024)
                    throw new InvalidOperationException("Select a source image smaller than 32 MB.");
                diffusionArguments.AddRange(["-i", image, "--strength", "0.65"]);
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(isVideo ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var directory = Path.Combine(ResultsDirectory, Guid.NewGuid().ToString("N"));
        var outputPath = Path.Combine(directory, isVideo ? "result.mp4" : "result.png");
        var intermediatePath = isVideo ? Path.Combine(directory, "clip.avi") : outputPath;
        var complete = false;
        try
        {
            progress?.Report(new("Waiting for the shared runtime…"));
            using var reservation = await reserveRuntime(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            progress?.Report(new("Checking the Vulkan generation pack…"));
            var devices = await RunAsync(worker, ["--list-devices"], token, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (!devices.Split('\n').Any(line => line.TrimStart().StartsWith("vulkan0\t", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The selected sd-cli.exe did not report Vulkan0. Check the pack and Vulkan driver.");
            if (isVideo)
            {
                progress?.Report(new("Checking FFmpeg’s H.264 encoder…"));
                await RunAsync(encoder!, [
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi",
                    "-i", "color=size=16x16:rate=1", "-frames:v", "1", "-c:v", "libx264", "-f", "null", "-"
                ], token, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }

            Directory.CreateDirectory(directory);
            progress?.Report(new(generationStatus));
            diffusionArguments.AddRange(["-p", request.Prompt.Trim(), "--seed", "-1", "-o", intermediatePath]);
            var expectedSteps = zImageTurbo is not null ? 8 : 20;
            var lastStep = 0;
            void ReadWorkerProgress(string line)
            {
                if (progress is null || !TryReadSamplingProgress(line, expectedSteps,
                    request.Mode == MediaGenerationMode.ImageToImage, out var step, out var total))
                    return;
                lock (diffusionArguments)
                {
                    if (step <= lastStep)
                        return;
                    lastStep = step;
                    progress.Report(new("Sampling", (double)step / total));
                }
            }

            await RunAsync(worker, diffusionArguments, token, onLine: progress is null ? null : ReadWorkerProgress).ConfigureAwait(false);
            RequireOutput(intermediatePath, isVideo ? "AVI" : "PNG");

            if (isVideo)
            {
                progress?.Report(new("Encoding the MP4 preview…"));
                await RunAsync(encoder!, [
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-protocol_whitelist", "file",
                    "-i", intermediatePath, "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p",
                    "-movflags", "+faststart", "-progress", "pipe:1", "-nostats", outputPath
                ], token, onLine: progress is null ? null : line =>
                {
                    if (line.StartsWith("frame=", StringComparison.Ordinal) && int.TryParse(line.AsSpan(6), out var frames))
                        progress.Report(new("Encoding preview", Math.Clamp(frames / 33d, 0, 1)));
                }).ConfigureAwait(false);
                RequireOutput(outputPath, "MP4");
                File.Delete(intermediatePath);
            }

            token.ThrowIfCancellationRequested();
            var result = new MediaGenerationResult(outputPath, request.Mode, request.Scope, DateTimeOffset.UtcNow);
            await WriteResultMetadataAsync(directory, result, token).ConfigureAwait(false);
            complete = true;
            return result;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException(isVideo ? "Video generation reached the 30-minute limit."
                : "Image generation reached the 10-minute limit.");
        }
        finally
        {
            if (!complete)
            {
                DeleteIncomplete(intermediatePath);
                if (isVideo)
                    DeleteIncomplete(outputPath);
                try { Directory.Delete(directory); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string RequireWeights(string path, ModelAssignment assignment)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 })
            path = "";
        if (ModelLibrary.AssignmentError(path, assignment) is { } error)
            throw new InvalidOperationException(error);
        return Path.GetFullPath(path);
    }

    private static string RequireFile(string? path, string name, params string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            Path.GetPathRoot(path) is not { Length: 3 } ||
            !extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException($"Choose {name} on a local drive.");
        return Path.GetFullPath(path);
    }

    private static void RequireOutput(string path, string format)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException($"The worker did not produce a {format} file.");
        Span<byte> header = stackalloc byte[12];
        using var file = File.OpenRead(path);
        var count = file.ReadAtLeast(header, header.Length, false);
        var valid = count == header.Length && format switch
        {
            "PNG" => header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            "AVI" => header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("AVI "u8),
            "MP4" => header[4..8].SequenceEqual("ftyp"u8),
            _ => false
        };
        if (!valid)
            throw new InvalidOperationException($"The worker produced an invalid {format} file.");
    }

    private static void DeleteIncomplete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // sd-cli also prints counters for model loading and VAE tiles. Only timed sampling steps count here.
    private static readonly Regex StepCounter = new(
        @"^\s*\|[=> ]+\|\s*(\d{1,3})/(\d{1,3})\s*-\s*\d+(?:[.,]\d+)?\s*(?:s/it|it/s)",
        RegexOptions.CultureInvariant);

    internal static bool TryReadSamplingProgress(string line, int expectedSteps, bool partial, out int step, out int total)
    {
        step = total = 0;
        var match = StepCounter.Match(line);
        return match.Success && int.TryParse(match.Groups[1].Value, out step) &&
            int.TryParse(match.Groups[2].Value, out total) && step > 0 && step <= total &&
            (total == expectedSteps || (partial && total > 1 && total < expectedSteps));
    }

    private static async Task<string> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token,
        TimeSpan? stageLimit = null, Action<string>? onLine = null)
    {
        using var stage = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (stageLimit is { } limit)
            stage.CancelAfter(limit);
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var job = new WindowsJob();
        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new InvalidOperationException($"Windows could not start {Path.GetFileName(executable)}.");

        try
        {
            try { job.Own(process); }
            catch (Win32Exception) when (process.HasExited) { }
            var output = ReadTailAsync(process.StandardOutput, stage.Token, onLine);
            var errors = ReadTailAsync(process.StandardError, stage.Token, onLine);
            await Task.WhenAll(process.WaitForExitAsync(stage.Token), output, errors).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var details = (await errors + "\n" + await output).Trim();
                if (details.Length > 1400)
                    details = details[^1400..];
                throw new InvalidOperationException($"{Path.GetFileName(executable)} exited with code {process.ExitCode}. {details}");
            }
            return await output + "\n" + await errors;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"{Path.GetFileName(executable)} did not respond to the compatibility check.");
        }
        finally
        {
            job.Dispose();
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader stream, CancellationToken cancellation, Action<string>? onLine)
    {
        var line = onLine is null ? null : new System.Text.StringBuilder(256);
        var tail = new char[4096];
        var chunk = new char[1024];
        var count = 0;
        var position = 0;
        while (await stream.ReadAsync(chunk.AsMemory(), cancellation).ConfigureAwait(false) is var read && read != 0)
        {
            for (var index = 0; index < read; index++)
            {
                if (line is not null)
                {
                    if (chunk[index] is '\r' or '\n')
                    {
                        if (line.Length > 0)
                            onLine!(line.ToString());
                        line.Clear();
                    }
                    else if (line.Length < 512)
                        line.Append(chunk[index]);
                }
                tail[position] = chunk[index];
                position = (position + 1) % tail.Length;
            }
            count = Math.Min(count + read, tail.Length);
        }
        if (line is { Length: > 0 })
            onLine!(line.ToString());
        return count < tail.Length ? new string(tail, 0, count)
            : new string(tail, position, tail.Length - position) + new string(tail, 0, position);
    }
}
