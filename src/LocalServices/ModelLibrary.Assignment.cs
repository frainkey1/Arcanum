using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public enum ModelAssignment { Text, Vision, Projector, StableDiffusion, WanCheckpoint, WanEncoder, WanVae, ZImageTransformer, ZImageEncoder, ZImageVae }

public sealed partial class ModelLibrary
{
    private static readonly ConcurrentDictionary<string, LocalModelFile> AssignmentMetadata =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex VisionModelName = new(
        @"\b(?:smol[ -]?vlm|llava|bakllava|idefics[23]?|qwen[23](?:[. _-]5)?[ _-]*(?:vl|omni)|minicpm[ _-]*(?:v|o)|internvl|gemma[ _-]*3n?|pixtral|mistral[ _-]*small[ _-]*3|moondream|cogvlm|llama[ _-]*3[. _-]*2[ _-]*\d+b[ _-]*vision|llama[ _-]*4|deepseek[ _-]*vl|glm[ _-]*4[. _-]*\d*v|phi[ _-]*3(?:[. _-]*5)?[ _-]*vision|phi[ _-]*4[ _-]*multimodal|lfm2[. _-]*vl|granite[ _-]*vision)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ModelSize = new(@"\b\d+(?:[.]\d+)?[ ]*[bm]\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool CanAssignTextModel(LocalModelFile? model) =>
        model is { Role: "Chat", State: LocalModelState.Available };

    public static bool CanAssignTextModel(string? path) =>
        CanAssignTextModel(ReadAssignmentMetadata(path));

    public static string? AssignmentError(string? path, ModelAssignment assignment, string? companion = null)
    {
        if (string.Equals(Path.GetExtension(path), ".gguf", StringComparison.OrdinalIgnoreCase))
        {
            var model = ReadAssignmentMetadata(path);
            if (model is not null)
            {
                if (model.State is not (LocalModelState.Available or LocalModelState.Incompatible))
                    return model.StatusDetail;
                var other = ReadAssignmentMetadata(companion);
                var suitable = assignment switch
                {
                    ModelAssignment.Text => CanAssignTextModel(model),
                    ModelAssignment.Vision => CanAssignTextModel(model) && (VisionFamily(model) is not null ||
                        other is { HasVisionEncoder: true } && SameModelName(model, other)) &&
                        !IsTextOnlyVisionFamilyVariant(model),
                    ModelAssignment.Projector => model.HasVisionEncoder && ProjectorMatches(other, model),
                    ModelAssignment.StableDiffusion => model.IsStableDiffusion15,
                    ModelAssignment.WanEncoder => model.IsWanTextEncoder,
                    ModelAssignment.ZImageTransformer => model.IsZImageTransformer,
                    ModelAssignment.ZImageEncoder => CanAssignTextModel(model) && model.IsZImageTextEncoder,
                    _ => false
                };
                if (suitable)
                    return null;
            }
        }
        else if (assignment is ModelAssignment.StableDiffusion or ModelAssignment.WanCheckpoint or
            ModelAssignment.WanVae or ModelAssignment.ZImageVae)
        {
            if (path is not null && CompatibleSafetensors(path, assignment))
                return null;
        }

        return assignment switch
        {
            ModelAssignment.Text => "Choose a GGUF text-generation model.",
            ModelAssignment.Vision => "Choose a vision-capable GGUF model for image and video analysis.",
            ModelAssignment.Projector => "Choose a vision projector GGUF that matches the selected vision model.",
            ModelAssignment.StableDiffusion => "Choose a complete Stable Diffusion 1.x checkpoint compatible with the 1.5 workflow.",
            ModelAssignment.WanCheckpoint => "Choose the Wan 2.1 T2V 1.3B checkpoint.",
            ModelAssignment.WanEncoder => "Choose a Wan UMT5-XXL encoder GGUF.",
            ModelAssignment.WanVae => "Choose the Wan 2.1 VAE weights.",
            ModelAssignment.ZImageTransformer => "Choose the Z-Image-Turbo transformer GGUF.",
            ModelAssignment.ZImageEncoder => "Choose the Qwen3 4B text encoder GGUF for Z-Image-Turbo.",
            ModelAssignment.ZImageVae => "Choose the FLUX VAE weights for Z-Image-Turbo.",
            _ => "Choose compatible model weights."
        };
    }

    private static LocalModelFile? ReadAssignmentMetadata(string? path)
    {
        if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".gguf", StringComparison.OrdinalIgnoreCase))
            return null;

        var info = new FileInfo(path!);
        if (info.Exists && AssignmentMetadata.TryGetValue(info.FullName, out var cached) &&
            info.LastWriteTimeUtc == cached.ModifiedUtc && info.Length == cached.SizeBytes)
            return cached;

        var model = Inspect(info.FullName);
        AssignmentMetadata[info.FullName] = model;
        return model;
    }

    private static string? VisionFamily(LocalModelFile model)
    {
        var match = VisionModelName.Match($"{model.Architecture} {model.Name} {Path.GetFileNameWithoutExtension(model.Path)}"
            .Replace("qwen2vl", "qwen2-vl", StringComparison.OrdinalIgnoreCase)
            .Replace("qwen25vl", "qwen2.5-vl", StringComparison.OrdinalIgnoreCase)
            .Replace("qwen3vl", "qwen3-vl", StringComparison.OrdinalIgnoreCase));
        return match.Success ? string.Concat(match.Value.Where(char.IsLetterOrDigit)).ToLowerInvariant() : null;
    }

    private static bool IsTextOnlyVisionFamilyVariant(LocalModelFile model) =>
        VisionFamily(model) == "gemma3" &&
        ModelSize.Match(model.Name).Value.Replace(" ", "").ToLowerInvariant() is "1b" or "270m";

    private static bool SameModelName(LocalModelFile model, LocalModelFile projector) =>
        string.Equals(model.Name, projector.Name, StringComparison.OrdinalIgnoreCase);

    private static bool ProjectorMatches(LocalModelFile? model, LocalModelFile projector)
    {
        if (model is null || SameModelName(model, projector))
            return true;
        var modelFamily = VisionFamily(model);
        var projectorFamily = VisionFamily(projector);
        if (modelFamily is null || projectorFamily is null)
            return true;
        if (modelFamily != projectorFamily)
            return false;
        var modelSize = ModelSize.Match(model.Name);
        var projectorSize = ModelSize.Match(projector.Name);
        return !modelSize.Success || !projectorSize.Success ||
            string.Equals(modelSize.Value.Replace(" ", ""), projectorSize.Value.Replace(" ", ""),
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasStableDiffusion15Tensors(IReadOnlySet<string> names) =>
        names.Contains("model.diffusion_model.input_blocks.0.0.weight") &&
        names.Contains("cond_stage_model.transformer.text_model.embeddings.token_embedding.weight") &&
        names.Contains("first_stage_model.decoder.conv_in.weight");

    private static bool CompatibleSafetensors(string path, ModelAssignment assignment)
    {
        var extension = Path.GetExtension(path);
        if (!string.Equals(extension, ".safetensors", StringComparison.OrdinalIgnoreCase) &&
            !(assignment == ModelAssignment.ZImageVae && string.Equals(extension, ".sft", StringComparison.OrdinalIgnoreCase)))
            return false;

        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            var size = reader.ReadUInt64();
            if (size > 32 * 1024 * 1024 || size > (ulong)(reader.BaseStream.Length - sizeof(ulong)))
                return false;
            using var json = JsonDocument.Parse(reader.ReadBytes((int)size));
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var tensors = json.RootElement;
            return assignment switch
            {
                ModelAssignment.StableDiffusion => HasStableDiffusion15Tensors(
                    tensors.EnumerateObject().Select(tensor => tensor.Name).ToHashSet(StringComparer.Ordinal)) &&
                    HasShape(tensors, "cond_stage_model.transformer.text_model.embeddings.token_embedding.weight", 49408, 768) &&
                    HasShape(tensors, "model.diffusion_model.input_blocks.0.0.weight", 320, 4, 3, 3),
                ModelAssignment.WanCheckpoint =>
                    HasShape(tensors, "model.diffusion_model.patch_embedding.weight", 1536, 16, 1, 2, 2) ||
                    HasShape(tensors, "patch_embedding.weight", 1536, 16, 1, 2, 2),
                ModelAssignment.WanVae => HasShape(tensors, "decoder.conv1.weight", 384, 16, 3, 3, 3) &&
                    HasShape(tensors, "encoder.conv1.weight", 96, 3, 3, 3, 3),
                ModelAssignment.ZImageVae => HasShape(tensors, "decoder.conv_in.weight", 512, 16, 3, 3) &&
                    HasShape(tensors, "encoder.conv_out.weight", 32, 512, 3, 3),
                _ => false
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool HasShape(JsonElement tensors, string name, params int[] expected) =>
        tensors.TryGetProperty(name, out var tensor) && tensor.ValueKind == JsonValueKind.Object &&
        tensor.TryGetProperty("shape", out var shape) && shape.ValueKind == JsonValueKind.Array &&
        shape.GetArrayLength() == expected.Length && shape.EnumerateArray().Select((dimension, index) =>
            dimension.ValueKind == JsonValueKind.Number && dimension.TryGetInt32(out var value) && value == expected[index])
            .All(matches => matches);
}

