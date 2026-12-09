using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record HubFile(string Repository, string Revision, string Path, long Size, string? Sha256)
{
    internal static bool ValidRepository(string? repository) =>
        repository is not null && Regex.IsMatch(repository, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,95}/[A-Za-z0-9][A-Za-z0-9_.-]{0,95}\z");

    internal bool IsValid => ValidRepository(Repository) && Revision is { Length: 40 } && Revision.All(Uri.IsHexDigit) &&
        Path is { Length: > 5 and <= 512 } && Path.Split('/').All(part => part.Length is > 0 and <= 180 &&
            part is not ("." or "..") && part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0) &&
        Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) &&
        Size is > 0 and < 100L * 1024 * 1024 * 1024 * 1024 &&
        (Sha256 is null || Sha256.Length == 64 && Sha256.All(Uri.IsHexDigit));

    internal Uri DownloadUri => new($"https://huggingface.co/{Repository}/resolve/{Revision}/" +
        string.Join("/", Path.Split('/').Select(Uri.EscapeDataString)));
}

public sealed record HubCatalogPage(IReadOnlyList<string> Repositories, Uri? NextPage);

public sealed class HuggingFaceCatalog(HttpClient http)
{
    private const int HeaderBytes = 64 * 1024;
    private readonly SemaphoreSlim headerSlots = new(8);
    private readonly ConcurrentDictionary<HubFile, GgufKind> checkedHeaders = new();
    public static bool IsDirectLookup(string query) => HubFile.ValidRepository(query) ||
        Uri.TryCreate(query, UriKind.Absolute, out _);

    public static string? RepositoryLookup(string query)
    {
        if (HubFile.ValidRepository(query))
            return query;
        if (!Uri.TryCreate(query, UriKind.Absolute, out var url) || !IsHubUrl(url))
            return null;
        var repository = Uri.UnescapeDataString(url.AbsolutePath).Trim('/');
        return HubFile.ValidRepository(repository) ? repository : null;
    }

    public HuggingFaceCatalog() : this(Client) { }

    internal static HttpClient Client { get; } = new(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(40),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    public async Task<HubCatalogPage> ListAsync(string query, Uri? nextPage, CancellationToken token)
    {
        if (query.Length > 512)
            throw new ArgumentException("Enter a shorter model name.");
        var url = nextPage ?? new Uri("https://huggingface.co/api/models?filter=gguf" +
            $"&gated=false&sort=downloads&direction=-1&limit=25&search={Uri.EscapeDataString(query)}");
        if (!IsListingUrl(url))
            throw new InvalidDataException("Hugging Face returned an invalid catalog page link.");
        using var response = await GetAsync(url, token);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var repositories = json.RootElement.EnumerateArray().Select(item => ReadString(item, "id"))
            .OfType<string>().Where(HubFile.ValidRepository).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Uri? next = null;
        if (response.Headers.TryGetValues("Link", out var links))
        {
            var link = Regex.Match(string.Join(",", links), "(?:^|,)\\s*<([^>]+)>\\s*;\\s*rel=\"next\"");
            if (link.Success && Uri.TryCreate(url, link.Groups[1].Value, out var candidate) &&
                IsListingUrl(candidate) && candidate != url)
                next = candidate;
        }
        return new(repositories, next);
    }

    private static bool IsListingUrl(Uri url) => IsHubUrl(url) && url.AbsolutePath == "/api/models";

    private static bool IsHubUrl(Uri url) => url.IsAbsoluteUri && url.Scheme == "https" &&
        url.Host == "huggingface.co" && url.IsDefaultPort && url.UserInfo.Length == 0;

    public async Task<ModelCatalogEntry[]> SearchAsync(string input, CancellationToken token)
    {
        input = input.Trim();
        if (input.Length is 0 or > 512)
            throw new ArgumentException("Enter a model name or a Hugging Face link.");
        if (RepositoryLookup(input) is { } directRepository)
            return await ReadRepositoryAsync(directRepository, token);
        if (Uri.TryCreate(input, UriKind.Absolute, out var url))
        {
            if (!IsHubUrl(url))
                throw new ArgumentException("Use a public Hugging Face model link.");
            var parts = Uri.UnescapeDataString(url.AbsolutePath).Trim('/').Split('/');
            if (parts.Length < 2)
                throw new ArgumentException("Use a link to a Hugging Face model repository.");
            var repository = $"{parts[0]}/{parts[1]}";
            if (parts.Length > 2 && (parts.Length < 5 || parts[2] is not ("blob" or "resolve")))
                throw new ArgumentException("Use a model repository or GGUF file link.");
            return await ReadRepositoryAsync(repository, token, parts.Length >= 5 ? parts[3] : null,
                parts.Length >= 5 ? string.Join("/", parts.Skip(4)) : null);
        }
        var page = await ListAsync(input, null, token);
        var entries = await Task.WhenAll(page.Repositories.Select(async name =>
        {
            try { return await ReadRepositoryAsync(name, token); }
            catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.NotFound or
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) { return []; }
        }));
        return entries.SelectMany(items => items.Take(16)).ToArray();
    }

    public async Task<ModelCatalogEntry[]> ReadRepositoryAsync(string repository, CancellationToken token,
        string? revision = null, string? exactFile = null)
    {
        if (!HubFile.ValidRepository(repository) || revision is not null &&
            !Regex.IsMatch(revision, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,95}\z"))
            throw new ArgumentException("The Hugging Face model or revision is invalid.");
        using var metadata = await ReadJsonAsync($"api/models/{repository}" +
            (revision is null ? "" : $"/revision/{Uri.EscapeDataString(revision)}") + "?blobs=true", token);
        var model = metadata.RootElement;
        if (model.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Hugging Face returned invalid model details.");
        if (model.TryGetProperty("gated", out var gated) && gated.ValueKind is not (JsonValueKind.False or JsonValueKind.Null) ||
            model.TryGetProperty("private", out var restricted) && restricted.ValueKind == JsonValueKind.True)
            return [];
        var commit = ReadString(model, "sha");
        if (commit is not { Length: 40 } || !commit.All(Uri.IsHexDigit) ||
            !model.TryGetProperty("siblings", out var siblings) || siblings.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Hugging Face returned incomplete model details.");
        var task = ReadString(model, "pipeline_tag");
        var chatTask = task is null or "text-generation" or "text2text-generation" or "conversational" or "image-text-to-text";
        var license = model.TryGetProperty("cardData", out var card) ? ReadString(card, "license") : null;
        var labels = model.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            ? tags.EnumerateArray().Where(tag => tag.ValueKind == JsonValueKind.String).Select(tag => tag.GetString()).ToArray() : [];
        license ??= labels.FirstOrDefault(tag => tag?.StartsWith("license:", StringComparison.Ordinal) == true)?[8..];
        var abliterated = labels.Any(ModelCatalogEntry.MatchesAbliterationTerm);
        var publisher = repository.Split('/')[0];
        var files = new List<HubFile>();
        foreach (var item in siblings.EnumerateArray())
        {
            var path = ReadString(item, "rfilename");
            if (path is null || exactFile is not null && !string.Equals(path, exactFile, StringComparison.Ordinal) ||
                !item.TryGetProperty("size", out var bytes) || bytes.ValueKind != JsonValueKind.Number || !bytes.TryGetInt64(out var size))
                continue;
            var file = new HubFile(repository, commit, path, size,
                item.TryGetProperty("lfs", out var lfs) ? ReadString(lfs, "sha256") : null);
            if (file.IsValid)
                files.Add(file);
        }
        var entries = await Task.WhenAll(files.Select(async file =>
        {
            var kind = await GetFileKindAsync(file, token);
            if (!chatTask && kind == GgufKind.Standalone)
                kind = GgufKind.OtherModel;
            var name = System.IO.Path.GetFileName(file.Path);
            var quant = Regex.Match(name, @"(?:IQ|Q|TQ)[1-8](?:_[A-Za-z0-9]+)*|BF16|F16|F32", RegexOptions.IgnoreCase).Value;
            var (role, details) = kind switch
            {
                GgufKind.Standalone => ("Chat", "Standalone weights. Runtime compatibility is checked when loading."),
                GgufKind.Projector => ("Projector", "Companion for multimodal input. It requires a matching base model."),
                GgufKind.Adapter => ("Adapter", "Weights that modify a matching base model."),
                GgufKind.Calibration => ("Calibration", "Calibration data used for quantization."),
                GgufKind.Shard => ("Shard", "One file from a model split across multiple GGUFs."),
                GgufKind.Auxiliary => ("Auxiliary", "Companion data used with a base model."),
                GgufKind.OtherModel => ("Other model", "Model weights for a task outside Arcanum text chat."),
                _ => ("Unverified", "The available metadata did not identify a standalone model.")
            };
            return new ModelCatalogEntry(repository.Split('/')[1], publisher, commit[..7], name, role,
                quant.Length == 0 ? "Unspecified" : quant.ToUpperInvariant(), file.Size, license ?? "See model card",
                $"https://huggingface.co/{repository}", details, Remote: file, Kind: kind, AbliteratedTag: abliterated);
        }));
        return entries.OrderByDescending(entry => entry.IsStandalone).ThenByDescending(entry => entry.Quantization == "Q4_K_M")
            .ThenBy(entry => entry.SizeBytes).ToArray();
    }

    private async Task<GgufKind> GetFileKindAsync(HubFile file, CancellationToken token)
    {
        var hint = ModelLibrary.GgufNameHint(file.Path);
        if (hint != GgufKind.Unverified)
            return hint;
        if (checkedHeaders.TryGetValue(file, out var cached))
            return cached;

        await headerSlots.WaitAsync(token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var bytes = new byte[(int)Math.Min(file.Size, HeaderBytes)];
            using var request = new HttpRequestMessage(HttpMethod.Get, file.DownloadUri);
            request.Headers.Range = new RangeHeaderValue(0, bytes.Length - 1);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var range = response.Content.Headers.ContentRange;
            if (!(response.StatusCode == HttpStatusCode.PartialContent && range?.From == 0 && range.Length == file.Size) &&
                !(response.StatusCode == HttpStatusCode.OK && file.Size <= HeaderBytes && response.Content.Headers.ContentLength == file.Size))
                return GgufKind.Unverified;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token);
            var result = ModelLibrary.ClassifyGgufHeader(bytes, count, token);
            if (result != GgufKind.Unverified && checkedHeaders.Count < 2_048)
                checkedHeaders.TryAdd(file, result);
            return result;
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
        {
            return GgufKind.Unverified;
        }
        finally { headerSlots.Release(); }
    }

    private async Task<JsonDocument> ReadJsonAsync(string path, CancellationToken token)
    {
        using var response = await GetAsync(new Uri("https://huggingface.co/" + path), token);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken token)
    {
        var response = await http.GetAsync(url, token);
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
            return response.EnsureSuccessStatusCode();
    }

    private static string? ReadString(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() : null;
}
