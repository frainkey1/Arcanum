using System.Text;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public enum LocalModelState { Available, Missing, Incomplete, Incompatible, Corrupted, Unreadable }

public sealed record LocalModelFile(string Path, string Name, LocalModelState State,
    long SizeBytes = 0, DateTime ModifiedUtc = default, string Architecture = "", string Quantization = "",
    string Role = "", long ContextLength = 0, string License = "", string StatusDetail = "", long CacheBytesPerToken = 0)
{
    internal bool HasVisionEncoder { get; init; }
    internal bool IsStableDiffusion15 { get; init; }
    internal bool IsZImageTransformer { get; init; }
    internal bool IsZImageTextEncoder { get; init; }
    internal bool IsWanTextEncoder { get; init; }
    public bool SupportsReasoningEffort { get; init; }
}

public sealed partial class ModelLibrary
{
    private static readonly UTF8Encoding GgufEncoding = new(false, true);
    private static readonly Regex ShardName = new(@"^(.*)-([0-9]{5})-of-([0-9]{5})\.gguf$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly string[] FileTypes =
    [
        "F32", "F16", "Q4_0", "Q4_1", "", "", "", "Q8_0", "Q5_0", "Q5_1", "Q2_K", "Q3_K_S",
        "Q3_K_M", "Q3_K_L", "Q4_K_S", "Q4_K_M", "Q5_K_S", "Q5_K_M", "Q6_K", "IQ2_XXS", "IQ2_XS",
        "Q2_K_S", "IQ3_XS", "IQ3_XXS", "IQ1_S", "IQ4_NL", "IQ3_S", "IQ3_M", "IQ2_S", "IQ2_M", "IQ4_XS",
        "IQ1_M", "BF16", "", "", "", "TQ1_0", "TQ2_0", "MXFP4", "NVFP4", "Q1_0", "Q2_0", "F8_E4M3"
    ];
    private static readonly int[] MetadataTypeWidths = [1, 1, 2, 2, 4, 4, 4, 1, 0, 0, 8, 8, 8];

    // Elements and serialized bytes per block, from the GGML type layouts.
    private static readonly (uint Elements, uint Bytes)[] TensorTypes =
    [
        (1, 4), (1, 2), (32, 18), (32, 20), (0, 0), (0, 0), (32, 22), (32, 24), (32, 34), (32, 36),
        (256, 84), (256, 110), (256, 144), (256, 176), (256, 210), (256, 292), (256, 66), (256, 74),
        (256, 98), (256, 50), (32, 18), (256, 110), (256, 82), (256, 136), (1, 1), (1, 2), (1, 4),
        (1, 8), (1, 8), (256, 56), (1, 2), (0, 0), (0, 0), (0, 0), (256, 54), (256, 66),
        (0, 0), (0, 0), (0, 0), (32, 17), (64, 36), (128, 18), (64, 18), (1, 1)
    ];

    public static LocalModelFile Inspect(string path, CancellationToken cancellationToken = default) =>
        Inspect(path, cancellationToken, stagedDownload: false);

    internal static LocalModelFile InspectGgufContainer(string path, CancellationToken cancellationToken) =>
        Inspect(path, cancellationToken, stagedDownload: true, containerOnly: true);

    private static LocalModelFile Inspect(string path, CancellationToken cancellationToken, bool stagedDownload,
        bool containerOnly = false)
    {
        var file = new FileInfo(path);
        var result = new LocalModelFile(file.FullName, System.IO.Path.GetFileNameWithoutExtension(file.Name),
            LocalModelState.Available);
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            result = result with { SizeBytes = stream.Length, ModifiedUtc = file.LastWriteTimeUtc };
            if (!stagedDownload && !file.Extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase))
                return result with { State = LocalModelState.Incompatible, StatusDetail = "Choose a .gguf model file." };

            using var reader = new BinaryReader(stream, GgufEncoding, leaveOpen: true);
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual("GGUF"u8))
                return stream.Length < 4
                    ? result with { State = LocalModelState.Incomplete, StatusDetail = "The file ends before the GGUF header." }
                    : result with { State = LocalModelState.Corrupted, StatusDetail = "The file has no GGUF signature." };
            var version = reader.ReadUInt32();
            if (version is not (2 or 3))
                return result with { State = LocalModelState.Incompatible, StatusDetail = "Choose a little-endian GGUF v2 or v3 file." };

            var tensorCount = reader.ReadUInt64();
            var metadataCount = reader.ReadUInt64();
            if (tensorCount > 250_000 || metadataCount > 100_000)
                throw new InvalidDataException("The GGUF header declares an invalid number of fields.");
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            var numbers = new Dictionary<string, ulong>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var supportsReasoningEffort = false;
            bool? hasVisionEncoder = null;
            for (ulong i = 0; i < metadataCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = ReadText(reader, ushort.MaxValue);
                if (!keys.Add(key))
                    throw new InvalidDataException("The GGUF file declares a duplicate metadata key.");
                var type = reader.ReadUInt32();
                if (type == 8 && key is "general.name" or "general.architecture" or "general.type" or "general.license" or "general.basename" or "general.size_label")
                    strings[key] = ReadText(reader, 1024 * 1024);
                else if (type == 7 && key == "clip.has_vision_encoder")
                    hasVisionEncoder = reader.ReadBoolean();
                else if (type == 8 && key == "tokenizer.chat_template")
                    supportsReasoningEffort = ReadReasoningCapability(reader);
                else if ((type is 0 or 2 or 4 or 10) && (key is "general.file_type" or "general.alignment" or "split.count" ||
                    IsSizingMetadata(key)))
                    numbers[key] = type switch
                    {
                        0 => reader.ReadByte(),
                        2 => reader.ReadUInt16(),
                        4 => reader.ReadUInt32(),
                        _ => reader.ReadUInt64()
                    };
                else
                    SkipMetadata(reader, type, 0, cancellationToken);
            }

            var architecture = strings.GetValueOrDefault("general.architecture", "").ToLowerInvariant();
            var declaredType = strings.GetValueOrDefault("general.type", "").ToLowerInvariant();
            var role = architecture switch
            {
                "bert" or "nomic-bert" or "jina-bert-v2" or "jina-bert-v3" or "modern-bert" or "roberta" or "qwen3-embedding" => "Embedding",
                "clip" or "siglip" or "mmproj" => "Projector",
                "whisper" or "wavtokenizer-dec" or "lfm2audio" or "lfm2audio-tokenizer" or "lfm2audio-vocoder" => "Audio",
                "t5encoder" => "Encoder",
                _ when declaredType is "projector" or "clip-vision" => "Projector",
                _ when declaredType is "embedding" or "reranker" => "Embedding",
                _ when declaredType is "adapter" or "lora" or "imatrix" or "mtp" or "tokenizer" or "vocoder" ||
                    architecture is "controlvector" or "control-vector" ||
                    keys.Contains(architecture + ".pooling_type") ||
                    keys.Any(key => key.StartsWith("adapter.", StringComparison.Ordinal) ||
                        key.StartsWith("imatrix.", StringComparison.Ordinal)) => "Auxiliary",
                _ => "Chat"
            };
            var fileType = numbers.GetValueOrDefault("general.file_type", ulong.MaxValue);
            var quantization = fileType < (ulong)FileTypes.Length ? FileTypes[(int)fileType] : "";
            result = result with
            {
                Name = strings.GetValueOrDefault("general.name", result.Name),
                Architecture = architecture,
                Role = role,
                Quantization = quantization,
                ContextLength = (long)Math.Min(numbers.GetValueOrDefault(architecture + ".context_length"), long.MaxValue),
                License = strings.GetValueOrDefault("general.license", ""),
                CacheBytesPerToken = EstimateCacheBytesPerToken(numbers, architecture),
                SupportsReasoningEffort = role == "Chat" && supportsReasoningEffort
            };
            var alignment = numbers.GetValueOrDefault("general.alignment", 32ul);
            if (alignment == 0 || alignment > 1024 * 1024 || (alignment & (alignment - 1)) != 0)
                throw new InvalidDataException("The GGUF file declares an invalid tensor alignment.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            var dataBytes = ReadTensorTable(reader, tensorCount, alignment, names, out var clipEmbeddingWidth,
                cancellationToken);
            var isStableDiffusion15 = HasStableDiffusion15Tensors(names) && clipEmbeddingWidth == 768;
            var isZImageTransformer = names.Contains("noise_refiner.0.attention.qkv.weight") &&
                names.Contains("cap_embedder.1.weight");
            var isDiffusion = isStableDiffusion15 || isZImageTransformer ||
                names.Any(name => name.StartsWith("model.diffusion_model.", StringComparison.Ordinal));
            var hasProjectorTensors = names.Any(name => name.StartsWith("mm.", StringComparison.Ordinal));
            result = result with
            {
                Role = isDiffusion ? "Diffusion" : result.Role,
                IsStableDiffusion15 = isStableDiffusion15,
                IsZImageTransformer = isZImageTransformer,
                IsZImageTextEncoder = architecture == "qwen3" && numbers.GetValueOrDefault("qwen3.embedding_length") == 2560,
                HasVisionEncoder = role == "Projector" && hasVisionEncoder != false && hasProjectorTensors,
                IsWanTextEncoder = architecture == "t5encoder" &&
                    strings.GetValueOrDefault("general.basename", result.Name).Contains("umt5", StringComparison.OrdinalIgnoreCase) &&
                    (strings.GetValueOrDefault("general.size_label", result.Name).Contains("xxl", StringComparison.OrdinalIgnoreCase) ||
                        numbers.GetValueOrDefault("t5encoder.embedding_length") == 4096)
            };
            var aligned = checked(((ulong)stream.Position + alignment - 1) & ~(alignment - 1));
            if (tensorCount > 0 && checked(aligned + dataBytes) > (ulong)stream.Length)
                throw new EndOfStreamException();

            if (containerOnly)
                return result with { StatusDetail = "GGUF structure checked." };

            var shard = ShardName.Match(file.Name);
            if (numbers.GetValueOrDefault("split.count") > 1 || shard.Success)
                return CheckShards(result, file, shard);
            if (tensorCount == 0 || string.IsNullOrWhiteSpace(architecture) || result.Role != "Chat" ||
                GgufNameHint(file.Name) is not (GgufKind.Unverified or GgufKind.OtherModel))
                return result with
                {
                    State = LocalModelState.Incompatible,
                    StatusDetail = "Choose a standalone GGUF text generation model for chat."
                };
            return result with { StatusDetail = "GGUF structure checked. Select the model to test with the active runtime." };
        }
        catch (EndOfStreamException)
        {
            return result with { State = LocalModelState.Incomplete, StatusDetail = "The file is truncated. Restore or copy the complete GGUF." };
        }
        catch (InvalidDataException error)
        {
            return result with { State = LocalModelState.Corrupted, StatusDetail = error.Message };
        }
        catch (NotSupportedException error)
        {
            return result with { State = LocalModelState.Incompatible, StatusDetail = error.Message };
        }
        catch (Exception error) when (error is DecoderFallbackException or OverflowException)
        {
            return result with { State = LocalModelState.Corrupted, StatusDetail = "The GGUF file has invalid metadata or tensor dimensions." };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException)
        {
            return result with { State = LocalModelState.Missing, StatusDetail = "Reconnect the drive or relink to the model's current path." };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return result with { State = LocalModelState.Unreadable, StatusDetail = error.Message };
        }
    }

    private static string ReadText(BinaryReader reader, int limit)
    {
        var length = reader.ReadUInt64();
        if (length > (ulong)limit)
            throw new InvalidDataException("A GGUF metadata field is larger than the supported limit.");
        var bytes = reader.ReadBytes((int)length);
        if ((ulong)bytes.Length != length)
            throw new EndOfStreamException();
        return GgufEncoding.GetString(bytes);
    }

    private static bool ReadReasoningCapability(BinaryReader reader)
    {
        var length = reader.ReadUInt64();
        if (length > 1024 * 1024)
        {
            SkipBytes(reader.BaseStream, length);
            return false;
        }
        var bytes = reader.ReadBytes((int)length);
        if ((ulong)bytes.Length != length)
            throw new EndOfStreamException();
        var template = Encoding.UTF8.GetString(bytes);
        return template.Contains("enable_thinking", StringComparison.Ordinal) &&
            template.Contains("<think>", StringComparison.Ordinal) &&
            template.Contains("</think>", StringComparison.Ordinal);
    }

    private static void SkipMetadata(BinaryReader reader, uint type, int depth, CancellationToken token)
    {
        if (type >= MetadataTypeWidths.Length || depth > 8)
            throw new InvalidDataException("The GGUF file uses an invalid metadata type or array depth.");
        switch (type)
        {
            case 8:
                SkipBytes(reader.BaseStream, reader.ReadUInt64());
                break;
            case 9:
                var itemType = reader.ReadUInt32();
                var count = reader.ReadUInt64();
                if (itemType >= MetadataTypeWidths.Length)
                    throw new InvalidDataException("The GGUF file uses an invalid metadata array type.");
                var width = MetadataTypeWidths[itemType];
                if (width > 0)
                {
                    SkipBytes(reader.BaseStream, checked(count * (ulong)width));
                    return;
                }
                if (count > 20_000_000)
                    throw new InvalidDataException("The GGUF file declares an invalid metadata array size.");
                for (ulong i = 0; i < count; i++)
                {
                    if (i % 256 == 0)
                        token.ThrowIfCancellationRequested();
                    SkipMetadata(reader, itemType, depth + 1, token);
                }
                break;
            default:
                SkipBytes(reader.BaseStream, (ulong)MetadataTypeWidths[type]);
                break;
        }
    }

    private static void SkipBytes(Stream stream, ulong length)
    {
        if (length > (ulong)(stream.Length - stream.Position))
            throw new EndOfStreamException();
        stream.Position += (long)length;
    }

    private static ulong ReadTensorTable(BinaryReader reader, ulong count, ulong alignment, HashSet<string> names,
        out ulong clipEmbeddingWidth, CancellationToken token)
    {
        clipEmbeddingWidth = 0;
        var ranges = new List<(ulong Offset, ulong End)>();
        for (ulong i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var name = ReadText(reader, 1024);
            if (!names.Add(name))
                throw new InvalidDataException("The GGUF file declares a duplicate tensor name.");
            var dimensions = reader.ReadUInt32();
            if (dimensions is < 1 or > 4)
                throw new InvalidDataException("The GGUF file declares an invalid tensor dimension count.");
            var width = reader.ReadUInt64();
            if (name == "cond_stage_model.transformer.text_model.embeddings.token_embedding.weight")
                clipEmbeddingWidth = width;
            var elements = width;
            for (var dimension = 1; dimension < dimensions; dimension++)
                elements = checked(elements * reader.ReadUInt64());
            var type = reader.ReadUInt32();
            var offset = reader.ReadUInt64();
            if (type >= TensorTypes.Length || TensorTypes[type].Elements == 0)
                throw new NotSupportedException($"Tensor type {type} is outside this version's GGUF reader support.");
            var block = TensorTypes[type];
            if (elements == 0 || width % block.Elements != 0 || offset % alignment != 0)
                throw new InvalidDataException("The GGUF file has an invalid tensor shape or offset.");
            ranges.Add((offset, checked(offset + elements / block.Elements * block.Bytes)));
        }

        ulong end = 0;
        foreach (var range in ranges.OrderBy(range => range.Offset))
        {
            if (range.Offset < end)
                throw new InvalidDataException("The GGUF file declares overlapping tensors.");
            end = range.End;
        }
        return end;
    }

    private static bool IsSizingMetadata(string key)
    {
        var separator = key.IndexOf('.');
        return separator >= 0 && key[(separator + 1)..] is
            "context_length" or "block_count" or "embedding_length" or "attention.head_count" or
            "attention.head_count_kv" or "attention.key_length" or "attention.value_length";
    }

    private static long EstimateCacheBytesPerToken(Dictionary<string, ulong> metadata, string architecture)
    {
        var layers = metadata.GetValueOrDefault(architecture + ".block_count");
        var heads = metadata.GetValueOrDefault(architecture + ".attention.head_count");
        var kvHeads = metadata.GetValueOrDefault(architecture + ".attention.head_count_kv", heads);
        var embedding = metadata.GetValueOrDefault(architecture + ".embedding_length");
        var headSize = heads == 0 ? 0 : embedding / heads;
        var keySize = metadata.GetValueOrDefault(architecture + ".attention.key_length", headSize);
        var valueSize = metadata.GetValueOrDefault(architecture + ".attention.value_length", headSize);
        // llama.cpp's default K and V caches use two bytes per element.
        var estimate = 2.0 * layers * kvHeads * ((double)keySize + valueSize);
        return estimate is > 0 and < long.MaxValue ? (long)estimate : 0;
    }

    private static LocalModelFile CheckShards(LocalModelFile result, FileInfo file, Match shard)
    {
        if (!shard.Success || !int.TryParse(shard.Groups[3].Value, out var total) || total is < 2 or > 1000 ||
            !Enumerable.Range(1, total).All(index => File.Exists(System.IO.Path.Combine(file.DirectoryName!,
                $"{shard.Groups[1].Value}-{index:D5}-of-{total:D5}.gguf"))))
            return result with { State = LocalModelState.Incomplete, StatusDetail = "A split model is missing one or more GGUF shards." };
        return result with { State = LocalModelState.Incompatible, StatusDetail = "Import a standalone GGUF. This library imports one file per model." };
    }
}
