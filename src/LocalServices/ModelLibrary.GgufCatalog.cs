using System.Text;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public enum GgufKind { Unverified, Standalone, Projector, Adapter, Calibration, Shard, Auxiliary, OtherModel }

public sealed partial class ModelLibrary
{
    internal static GgufKind GgufNameHint(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (Regex.IsMatch(name, @"-\d{5}-of-\d{5}$", RegexOptions.IgnoreCase))
            return GgufKind.Shard;
        if (Regex.IsMatch(name, @"(?:^|[-_.])mmproj(?:$|[-_.])", RegexOptions.IgnoreCase))
            return GgufKind.Projector;
        if (Regex.IsMatch(name, @"(?:^imatrix(?:$|[-_.])|[._-]imatrix$)", RegexOptions.IgnoreCase))
            return GgufKind.Calibration;
        if (Regex.IsMatch(name, @"(?:^lora(?:$|[-_.])|[._-](?:lora|adapter)$)", RegexOptions.IgnoreCase))
            return GgufKind.Adapter;
        if (Regex.IsMatch(name, @"(?:^|[-_.])(?:control[-_.]?vector|refusal[-_.]direction)(?:$|[-_.])", RegexOptions.IgnoreCase))
            return GgufKind.Auxiliary;
        if (Regex.IsMatch(name, @"^(?:mtp|tokenizer|vocoder|draft[-_.]head)[-_.]", RegexOptions.IgnoreCase) ||
            path.Split('/', '\\').SkipLast(1).Any(part => part.Equals("MTP", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("engram", StringComparison.OrdinalIgnoreCase)))
            return GgufKind.Auxiliary;
        if (Regex.IsMatch(name, @"^(?:stories(?:260k|15m)|test-model-router-download)(?:$|[-_.])", RegexOptions.IgnoreCase))
            return GgufKind.OtherModel;
        return GgufKind.Unverified;
    }

    internal static GgufKind ClassifyGgufHeader(byte[] prefix, int count, CancellationToken token)
    {
        using var stream = new MemoryStream(prefix, 0, count, writable: false);
        using var reader = new BinaryReader(stream, GgufEncoding);
        var architecture = "";
        var declaredType = "";
        var modelKeys = new HashSet<string>(StringComparer.Ordinal);
        ulong tensors = 0;
        try
        {
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual("GGUF"u8) || reader.ReadUInt32() is not (2 or 3))
                return GgufKind.Unverified;
            tensors = reader.ReadUInt64();
            var fields = reader.ReadUInt64();
            if (tensors > 250_000 || fields > 100_000)
                return GgufKind.Unverified;
            for (ulong i = 0; i < fields; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = ReadText(reader, ushort.MaxValue);
                var type = reader.ReadUInt32();
                if (key.StartsWith("imatrix.", StringComparison.Ordinal))
                    return GgufKind.Calibration;
                if (key.StartsWith("adapter.", StringComparison.Ordinal))
                    return GgufKind.Adapter;
                if (key == "split.count" && type is 0 or 2 or 4 or 10)
                {
                    var shards = type switch { 0 => reader.ReadByte(), 2 => reader.ReadUInt16(), 4 => reader.ReadUInt32(), _ => reader.ReadUInt64() };
                    if (shards > 1)
                        return GgufKind.Shard;
                    continue;
                }
                if (type == 8 && key is "general.architecture" or "general.type")
                {
                    var value = ReadText(reader, 1024).ToLowerInvariant();
                    if (key == "general.architecture")
                        architecture = value;
                    else
                        declaredType = value;
                }
                else
                {
                    SkipMetadata(reader, type, 0, token);
                    if (type is 0 or 2 or 4 or 10 && (key.EndsWith(".block_count", StringComparison.Ordinal) ||
                        key.EndsWith(".context_length", StringComparison.Ordinal) || key.EndsWith(".embedding_length", StringComparison.Ordinal)))
                        modelKeys.Add(key);
                }
            }
        }
        catch (EndOfStreamException) { } // The bounded prefix can end inside tokenizer metadata.
        catch (Exception error) when (error is InvalidDataException or OverflowException or DecoderFallbackException)
        {
            return GgufKind.Unverified;
        }

        if (declaredType == "imatrix" || architecture == "imatrix")
            return GgufKind.Calibration;
        if (declaredType == "projector" || architecture is "clip" or "siglip" or "mmproj")
            return GgufKind.Projector;
        if (architecture is "controlvector" or "control-vector" || declaredType is "mtp" or "tokenizer" or "vocoder" ||
            architecture is "lfm2audio-tokenizer" or "lfm2audio-vocoder")
            return GgufKind.Auxiliary;
        if (declaredType is "adapter" or "lora")
            return GgufKind.Adapter;
        if (architecture is "bert" or "nomic-bert" or "jina-bert-v2" or "modern-bert" or "roberta" or "whisper")
            return GgufKind.OtherModel;
        if (tensors > 0 && architecture.Length > 0 && (declaredType == "model" || declaredType.Length == 0 &&
            modelKeys.Any(key => key.StartsWith(architecture + ".", StringComparison.Ordinal))))
            return GgufKind.Standalone;
        return GgufKind.Unverified;
    }
}
