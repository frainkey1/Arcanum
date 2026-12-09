using System.IO;
using System.Text.Json;
using Arcanum.LocalServices;

internal static class MediaGenerationChecks
{
    private static void WriteWeights(string path, Dictionary<string, int[]> shapes)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(shapes.ToDictionary(tensor => tensor.Key,
            tensor => new { shape = tensor.Value }));
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write((ulong)data.Length);
        writer.Write(data);
    }

    internal static async Task RunAsync(string directory)
    {
        var root = Path.Combine(directory, "media generation checks");
        Directory.CreateDirectory(root);
        var pack = new MediaGenerationPack();
        var reservationCount = 0;
        var generator = new LocalMediaGenerator(root, _ =>
        {
            reservationCount++;
            throw new InvalidOperationException("The invalid request reached the runtime.");
        });
        await RejectAsync(new(MediaGenerationMode.TextToImage, "snow on a branch", pack), "sd-cli.exe");

        var worker = Path.Combine(root, "sd-cli.exe");
        File.WriteAllText(worker, "The worker must never be launched for an invalid request.");
        pack = pack with { Worker = worker };
        await RejectAsync(new(MediaGenerationMode.TextToVideo, "snow on a branch", pack), "Wan");

        var checkpoint = Path.Combine(root, "image.safetensors");
        File.WriteAllText(checkpoint, "an invalid checkpoint");
        await RejectAsync(new(MediaGenerationMode.TextToImage, "snow on a branch", pack with { ImageCheckpoint = checkpoint }),
            "Stable Diffusion");
        WriteWeights(checkpoint, new()
        {
            ["model.diffusion_model.input_blocks.0.0.weight"] = [320, 4, 3, 3],
            ["cond_stage_model.transformer.text_model.embeddings.token_embedding.weight"] = [49408, 768],
            ["first_stage_model.decoder.conv_in.weight"] = [512, 4, 3, 3]
        });
        if (ModelLibrary.AssignmentError(checkpoint, ModelAssignment.WanVae) is null)
            throw new InvalidOperationException("An image checkpoint must not be assignable as the Wan video VAE.");
        pack = pack with { ImageCheckpoint = checkpoint };
        await RejectAsync(new(MediaGenerationMode.ImageToImage, "snow on a branch", pack), "source image");

        var transformer = Path.Combine(root, "z_image_turbo-Q4_K.gguf");
        var textEncoder = Path.Combine(root, "Qwen3-4B-Instruct-2507-Q4_K_M.gguf");
        var vae = Path.Combine(root, "ae.safetensors");
        var turboRequest = new MediaGenerationRequest(MediaGenerationMode.TextToImage, "snow on a branch",
            new(Worker: worker), ZImageTurbo: new(transformer, textEncoder, vae));
        await RejectAsync(turboRequest, "Z-Image-Turbo transformer");
        ModelLibraryChecks.WriteModel(transformer, 32, architecture: "",
            tensor: "noise_refiner.0.attention.qkv.weight", secondTensor: "cap_embedder.1.weight");
        await RejectAsync(turboRequest, "Qwen3");
        ModelLibraryChecks.WriteModel(textEncoder, 32, architecture: "qwen3", metadata: ("qwen3.embedding_length", 2560));
        await RejectAsync(turboRequest, "VAE");
        WriteWeights(vae, new()
        {
            ["decoder.conv_in.weight"] = [512, 16, 3, 3],
            ["encoder.conv_out.weight"] = [32, 512, 3, 3]
        });
        await RejectAsync(turboRequest with { Mode = MediaGenerationMode.ImageToImage }, "text-to-image");
        await RejectAsync(turboRequest with { Mode = MediaGenerationMode.TextToVideo }, "text-to-image");
        await RejectAsync(turboRequest with { SourceImage = "source.png" }, "text-to-image");

        if (reservationCount != 0 || Directory.Exists(Path.Combine(root, "media-results")))
            throw new InvalidOperationException("Invalid jobs must leave the shared runtime and output untouched.");

        await CheckReservationCancellationAsync(root, new(MediaGenerationMode.TextToImage, "snow on a branch", pack));
        await CheckReservationCancellationAsync(root, turboRequest);
        CheckRestoredResults(root);

        async Task RejectAsync(MediaGenerationRequest request, string expected)
        {
            try
            {
                await generator.GenerateAsync(request, CancellationToken.None);
            }
            catch (InvalidOperationException error) when (error.Message.Contains(expected, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            throw new InvalidOperationException($"Generation should report a missing {expected}.");
        }
    }

    private static void CheckRestoredResults(string root)
    {
        var message = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var anchoredDirectory = Path.Combine(root, "media-results", Guid.NewGuid().ToString("N"));
        var legacyDirectory = Path.Combine(root, "media-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(anchoredDirectory);
        Directory.CreateDirectory(legacyDirectory);
        byte[] pngHeader = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13];
        var anchored = Path.Combine(anchoredDirectory, "result.png");
        var legacy = Path.Combine(legacyDirectory, "result.png");
        File.WriteAllBytes(anchored, pngHeader);
        File.WriteAllBytes(legacy, pngHeader);
        File.WriteAllText(Path.Combine(anchoredDirectory, "result.json"), JsonSerializer.Serialize(new
        {
            Mode = 1, CompletedAt = DateTimeOffset.UtcNow,
            Scope = new { ConversationId = conversation, MessageId = message }
        }));
        var invalidDirectory = Path.Combine(root, "media-results", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(invalidDirectory);
        File.WriteAllText(Path.Combine(invalidDirectory, "result.png"), "unfinished");
        var restored = new LocalMediaGenerator(root, _ => throw new InvalidOperationException()).ReadHistory();
        if (restored.Count != 2 || !restored.Any(item => item.Path == anchored &&
                item.Mode == MediaGenerationMode.ImageToImage && item.Scope == new MediaGenerationScope(conversation, message)) ||
            !restored.Any(item => item.Path == legacy && item.Scope.MessageId is null))
            throw new InvalidOperationException("History must restore turn links, older unanchored results and skip invalid files.");
    }

    private static async Task CheckReservationCancellationAsync(string root, MediaGenerationRequest request)
    {
        using var cancellation = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
        var generator = new LocalMediaGenerator(root, token =>
        {
            waiting.SetResult();
            return gate.Task.WaitAsync(token);
        });
        var generation = generator.GenerateAsync(request, cancellation.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        try
        {
            await generation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException)
        {
            if (Directory.Exists(Path.Combine(root, "media-results")))
                throw new InvalidOperationException("Cancelling while waiting for the runtime must leave the output untouched.");
            return;
        }
        throw new InvalidOperationException("Cancellation should interrupt the wait for the shared runtime.");
    }
}
