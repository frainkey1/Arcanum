using System.IO;
using System.Security.Cryptography;
using Arcanum.LocalServices;

internal static class GgufToolChecks
{
    internal static async Task RunAsync(string quantizer, string source, string scratch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var directory = Directory.CreateDirectory(Path.Combine(scratch, $"gguf-{Guid.NewGuid():N}")).FullName;
        var uncompressed = Path.Combine(directory, "model-F16.gguf");
        var quantized = Path.Combine(directory, "model-Q4_K_M.gguf");

        await GgufMediaTools.ChangePrecisionAsync(quantizer, source, uncompressed, "F16", false, token);
        await GgufMediaTools.ChangePrecisionAsync(quantizer, uncompressed, quantized, "Q4_K_M", false, token);
        var f16 = ModelLibrary.Inspect(uncompressed, token);
        var q4 = ModelLibrary.Inspect(quantized, token);
        Require(f16 is { State: LocalModelState.Available, Quantization: "F16" } &&
            q4 is { State: LocalModelState.Available, Quantization: "Q4_K_M" } &&
            f16.SizeBytes > q4.SizeBytes, "The quantizer should write valid GGUFs with the requested precision.");

        string sha;
        await using (var original = File.OpenRead(quantized))
            sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(original, token));
        var blob = Path.Combine(directory, $"sha256-{sha}");
        File.Move(quantized, blob);
        var exported = Path.Combine(directory, "readable-model.gguf");
        var model = GgufMediaTools.InspectBlob(blob, token);
        Require(model is { State: LocalModelState.Available, Quantization: "Q4_K_M" },
            "A GGUF should be identified from the contents of an extensionless blob.");
        await GgufMediaTools.ExportBlobAsync(blob, exported, token);
        await using (var copy = File.OpenRead(exported))
            Require(File.Exists(blob) && Convert.ToHexStringLower(await SHA256.HashDataAsync(copy, token)) == sha,
                "Export should keep the blob and produce a byte-identical GGUF.");

        var invalidBlob = Path.Combine(directory, "sha256-" + new string('a', 64));
        await File.WriteAllTextAsync(invalidBlob, """{"not":"model weights"}""", token);
        var rejected = Path.Combine(directory, "invalid.gguf");
        try { await GgufMediaTools.ExportBlobAsync(invalidBlob, rejected, token); }
        catch (InvalidDataException) when (!File.Exists(rejected))
        {
            Console.WriteLine("F16 dequantization, Q4_K_M quantization, byte-identical blob export, and non-GGUF rejection passed.");
            return;
        }
        throw new InvalidOperationException("An Ollama blob other than GGUF must be rejected.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
