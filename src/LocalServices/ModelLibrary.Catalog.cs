using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record ModelCatalogEntry(string Name, string Publisher, string Version, string FileName, string Role,
    string Quantization, long SizeBytes, string License, string? PublisherUrl = null, string? Capabilities = null,
    string? Dependencies = null, DateOnly? ReleaseDate = null, int CacheBytesPerToken = 0, string? Sha256 = null,
    HubFile? Remote = null, string? StarterRepository = null, GgufKind? Kind = null, bool AbliteratedTag = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FeaturedExternalRepository { get; init; }

    private static readonly Regex AbliterationTerms = new(
        @"(?<![\p{L}\p{N}])(?:abliterated|abliteration|abliterant|obliterated|obliteration|obliterant|obliteratus|uncensored|explicit)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool MatchesAbliterationTerm(string? label) => label is not null && AbliterationTerms.IsMatch(label);

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAbliterated => IsStandalone && (AbliteratedTag || MatchesAbliterationTerm(Name) ||
        MatchesAbliterationTerm(Remote?.Repository) || MatchesAbliterationTerm(Remote?.Path ?? FileName));

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStandalone => Kind == GgufKind.Standalone || Kind is null && Remote is null &&
        string.Equals(Role, "Chat", StringComparison.OrdinalIgnoreCase);
    public long EstimateMemoryBytes(int contextTokens) =>
        SizeBytes + (long)CacheBytesPerToken * contextTokens + 256L * 1024 * 1024;
}

public sealed partial class ModelLibrary
{
    public const string ErgoRepository = "Amazon-FMR/Ergo";
    public const int ErgoPopularPosition = 5;

    private static readonly ModelCatalogEntry Ergo = new("Ergo", "Amazon-FMR", "main",
        "model.safetensors.index.json", "External model", "MXFP4", 626_000_000_000L,
        "amazon-ergo-open-weight-license", "https://huggingface.co/Amazon-FMR/Ergo",
        "Amazon publishes Ergo as MXFP4 Safetensors. Open the publisher page for supported runtimes and access details.")
        { FeaturedExternalRepository = ErgoRepository };

    private static readonly ModelCatalogEntry Starter = new("Qwen2.5 0.5B Instruct", "Qwen", "2.5",
        "qwen2.5-0.5b-instruct-q4_k_m.gguf", "Chat", "Q4_K_M", 491_400_032, "Apache-2.0",
        "https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF",
        "Text chat. Reference model used for Arcanum's CPU and Vulkan checks.",
        "Standalone GGUF. No separate model files.", new DateOnly(2024, 9, 19), 12_288,
        "74A4DA8C9FDBCD15BD1F6D01D621410D31C6FC00986F5EB687824E7B93D7A9DB", StarterRepository: "Qwen/Qwen2.5-0.5B-Instruct-GGUF");

    private static readonly ModelCatalogEntry[] StarterModels = [
        Starter,
        new("SmolLM2 360M Instruct", "bartowski", "2", "SmolLM2-360M-Instruct-Q4_K_M.gguf", "Chat", "Q4_K_M",
            270_590_880, "Apache-2.0", "https://huggingface.co/bartowski/SmolLM2-360M-Instruct-GGUF",
            "Lightweight text chat.", Sha256: "2fa3f013dcdd7b99f9b237717fa0b12d75bbb89984cc1274be1471a465bac9c2",
            StarterRepository: "bartowski/SmolLM2-360M-Instruct-GGUF"),
        new("Qwen2.5 1.5B Instruct", "Qwen", "2.5", "qwen2.5-1.5b-instruct-q4_k_m.gguf", "Chat", "Q4_K_M",
            1_117_320_736, "Apache-2.0", "https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF",
            "General text chat.", Sha256: "6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e",
            StarterRepository: "Qwen/Qwen2.5-1.5B-Instruct-GGUF"),
        new("Qwen2.5 Coder 1.5B Instruct", "Qwen", "2.5", "qwen2.5-coder-1.5b-instruct-q4_k_m.gguf", "Chat", "Q4_K_M",
            1_117_320_768, "Apache-2.0", "https://huggingface.co/Qwen/Qwen2.5-Coder-1.5B-Instruct-GGUF",
            "Coding and text chat.", Sha256: "cc324af070c2ecbfd324a30884d2f951a7ff756aba85cb811a6ec436933bb046",
            StarterRepository: "Qwen/Qwen2.5-Coder-1.5B-Instruct-GGUF"),
        new("SmolLM2 1.7B Instruct", "bartowski", "2", "SmolLM2-1.7B-Instruct-Q4_K_M.gguf", "Chat", "Q4_K_M",
            1_055_609_824, "Apache-2.0", "https://huggingface.co/bartowski/SmolLM2-1.7B-Instruct-GGUF",
            "Compact general text chat.", Sha256: "77665ea4815999596525c636fbeb56ba8b080b46ae85efef4f0d986a139834d7",
            StarterRepository: "bartowski/SmolLM2-1.7B-Instruct-GGUF"),
        new("LFM2.5 350M", "Liquid AI", "2.5", "LFM2.5-350M-Q4_K_M.gguf", "Chat", "Q4_K_M",
            229_312_224, "lfm1.0", "https://huggingface.co/LiquidAI/LFM2.5-350M-GGUF",
            "Lightweight text chat.", Sha256: "7e6f72643caafc9a68256686638c4d7916f2cec76d1df478d4c3ddcd95a6aed4",
            StarterRepository: "LiquidAI/LFM2.5-350M-GGUF")
    ];

    public static IReadOnlyList<string> PracticalRepositories { get; } =
        Array.AsReadOnly(StarterModels.Select(entry => entry.StarterRepository!).ToArray());

    // Download-ranked GGUF snapshot with a featured publisher listing.
    public static IReadOnlyList<string> PopularRepositories { get; } = Array.AsReadOnly(new[]
    {
        "ornith-ai/Ornith-1.5-9B-GGUF",
        "ornith-ai/Ornith-1.5-35B-A3B-GGUF",
        "peasantsmith/GLM-5.3-Flash-Maya-GGUF",
        "Qwen/Qwen3-14B-GGUF",
        ErgoRepository,
        "ornith-ai/Ornith-1.0-9B-GGUF",
        "ukisai/Swift-1.5-Qwen3.8-27B-GSQ-RCO-GGUF",
        "mistralai/Ministral-3-3B-Instruct-2512-GGUF",
        "OsaurusAI/Diplodocus-preview-GGUF",
        "unsloth/Qwen3-Coder-30B-A3B-Instruct-GGUF",
        "prism-ml/Ternary-Bonsai-2-27B-gguf",
        "Qwen/Qwen3-0.6B-GGUF",
        "prism-ml/Ternary-Bonsai-2.5-27B-GGUF",
        "DavidAU/LFM2.5-24B-A2B-Turbo-Brilliance-50X-NEO-MAX-Imatrix-GGUF",
        "ornith-ai/Ornith-1.0-35B-GGUF",
        "peculiar-ragdoll/Sharp-Spark-X2.5-4B-GGUF",
        "XHToken/Spark-X2.6-4B-GGUF",
        "Qwen/Qwen3-4B-GGUF",
        "turintech/Nemotron-3.5-Bolt-E4B-Artemis-GGUF",
        "Qwen/Qwen3-8B-GGUF",
        "empero-ai/Qwen3.8-35B-A3B-Distill-GGUF",
        "unsloth/GLM-5.3-Flash-GGUF",
        "AtomicChat/Qwen3.8-Flash-Next-GGUF",
        "openbmb/MiniCPM5-2B-GGUF",
        "unsloth/NVIDIA-Nemotron-3.5-Bolt-E4B-GGUF",
        "unsloth/gpt-oss-20b-GGUF"
    });

    public static IReadOnlyList<string> AbliteratedRepositories { get; } = Array.AsReadOnly(new[]
    {
        "JonathanColetti/Qwen3.8-27B-Uncensored-GGUF",
        "0bserverx/Qwen3.8-27B-Heretic-Abliterated-Uncensored-GGUF",
        "AtomicChat/LFM2.5-24B-A2B-Uncensored-GGUF"
    });

    public IReadOnlyList<ModelCatalogEntry> Catalog
    {
        get
        {
            lock (gate)
                return StarterModels.Where(starter => !(manifest.RefreshedStarterRepositories ?? [])
                        .Contains(starter.StarterRepository!, Paths))
                    .Append(Ergo).Concat(manifest.Catalog).Concat((manifest.OnlineCatalog ?? []).Select(ReclassifyCatalogEntry))
                    .DistinctBy(item => ((item.FeaturedExternalRepository ?? item.StarterRepository ?? item.Remote?.Repository ?? item.Publisher).ToUpperInvariant(),
                        (item.Remote?.Path ?? item.FileName).ToUpperInvariant())).ToArray();
        }
    }

    public int ImportCatalog(string path)
    {
        using var input = File.OpenRead(path);
        if (input.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Choose a catalog JSON file under 4 MB.");
        var entries = JsonSerializer.Deserialize<ModelCatalogEntry[]>(input,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (entries is null || entries.Length is 0 or > 10_000 || entries.Any(entry => entry is null || !Valid(entry)))
            throw new InvalidDataException("The catalog has an invalid model entry. Check its name, publisher, role, filename and size.");
        var imported = entries.Where(entry => !StarterModels.Any(starter => Paths.Equals(entry.FileName, starter.FileName)))
            .Select(entry => entry with { Remote = null, StarterRepository = null }).ToArray();
        lock (gate)
        {
            var merged = imported.Concat(manifest.Catalog).DistinctBy(item =>
                (item.Publisher.ToUpperInvariant(), item.FileName.ToUpperInvariant())).ToArray();
            Save(manifest with { Catalog = merged });
        }
        return imported.Length;
    }

    public ModelCatalogEntry[] ReplaceHubRepository(string repository, IReadOnlyList<ModelCatalogEntry> entries)
    {
        if (!HubFile.ValidRepository(repository) || entries.Any(entry => !Valid(entry) ||
            entry.Remote?.IsValid != true || !Paths.Equals(entry.Remote.Repository, repository)))
            throw new InvalidDataException("The refreshed GGUF details did not match the repository.");

        var starter = StarterModels.FirstOrDefault(entry => Paths.Equals(entry.StarterRepository, repository));
        lock (gate)
        {
            var cached = manifest.OnlineCatalog ?? [];
            var known = cached.Where(entry => Paths.Equals(entry.Remote?.Repository, repository) &&
                entry.Kind is not (null or GgufKind.Unverified)).ToLookup(entry => entry.Remote);
            var current = entries.Select(entry => entry.Kind == GgufKind.Unverified ? known[entry.Remote].FirstOrDefault() ?? entry : entry)
                .Select(ReclassifyCatalogEntry)
                .Select(entry => starter is null ? entry : entry with
                {
                    Name = starter.Name,
                    CacheBytesPerToken = Paths.Equals(starter.Sha256, entry.Remote!.Sha256) ? starter.CacheBytesPerToken : entry.CacheBytesPerToken
                }).DistinctBy(entry => entry.Remote!.Path, StringComparer.Ordinal).ToArray();
            var otherEntries = cached.Where(entry => !Paths.Equals(entry.Remote?.Repository, repository));
            var refreshedStarters = manifest.RefreshedStarterRepositories ?? [];
            Save(manifest with
            {
                OnlineCatalog = current.Concat(otherEntries)
                    .OrderByDescending(entry => PracticalRepositories.Contains(entry.Remote!.Repository, Paths))
                    .Take(1_000).ToArray(),
                RefreshedStarterRepositories = starter is not null && !refreshedStarters.Contains(repository, Paths)
                    ? [.. refreshedStarters, repository] : refreshedStarters
            });
            return current;
        }
    }

    private static ModelCatalogEntry ReclassifyCatalogEntry(ModelCatalogEntry entry)
    {
        if (entry.Remote is not { } remote)
            return entry;
        return GgufNameHint(remote.Path) switch
        {
            GgufKind.Auxiliary => entry with { Kind = GgufKind.Auxiliary, Role = "Auxiliary",
                Capabilities = "Draft, tokenizer, vocoder, or other companion data used with a base model." },
            GgufKind.OtherModel => entry with { Kind = GgufKind.OtherModel, Role = "Other model",
                Capabilities = "Model fixture used for testing." },
            _ => entry
        };
    }

    public static bool TryGetPublisherUrl(ModelCatalogEntry entry, out Uri? uri) =>
        Uri.TryCreate(entry.PublisherUrl, UriKind.Absolute, out uri) && uri.Scheme is "https" or "http";

    private static bool Valid(ModelCatalogEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Name) && !string.IsNullOrWhiteSpace(entry.Publisher) &&
        !string.IsNullOrWhiteSpace(entry.Version) && !string.IsNullOrWhiteSpace(entry.Role) &&
        !string.IsNullOrWhiteSpace(entry.Quantization) && !string.IsNullOrWhiteSpace(entry.License) &&
        !string.IsNullOrWhiteSpace(entry.FileName) && entry.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) == -1 &&
        entry.FileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
        entry.SizeBytes is > 0 and < 100L * 1024 * 1024 * 1024 * 1024 && entry.CacheBytesPerToken is >= 0 and <= 1_000_000_000 &&
        (entry.Sha256 is null || entry.Sha256 is { Length: 64 } && entry.Sha256.All(Uri.IsHexDigit)) &&
        (entry.PublisherUrl is null || TryGetPublisherUrl(entry, out _));
}
