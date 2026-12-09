using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class ModelLibraryChecks
{
    public static async Task RunAsync(string directory)
    {
        var root = Path.Combine(directory, "model-library");
        var sourceRoot = Path.Combine(root, "publisher", "model");
        Directory.CreateDirectory(sourceRoot);
        var source = Path.Combine(sourceRoot, "starter.gguf");
        WriteModel(source, payloadBytes: 3 * 1024 * 1024);
        var model = ModelLibrary.Inspect(source);
        Require(model.State == LocalModelState.Available && model.Name == "Test Chat" &&
            model.Architecture == "qwen2" && model.Quantization == "F32" && model.ContextLength == 4096,
            "Inventory should read the real GGUF metadata.");
        var previousPath = Path.Combine(root, "removed-folder", Path.GetFileName(source));
        var managed = Path.Combine(root, "managed");
        Require(ModelLibraryView.ResolveAssignedModelFolder(previousPath, managed, [model]) == sourceRoot,
            "A stale chat model link should reveal the only available folder containing the same GGUF filename.");
        var otherFolder = Directory.CreateDirectory(Path.Combine(root, "other-models")).FullName;
        var otherPath = Path.Combine(otherFolder, Path.GetFileName(source));
        File.Copy(source, otherPath);
        var bothModels = new[] { model, model with { Path = otherPath } };
        Require(ModelLibraryView.ResolveAssignedModelFolder(previousPath, managed, bothModels) is null,
            "A stale link with several matching files must leave the choice to the user.");
        Require(ModelLibraryView.ResolveAssignedModelFolder(source, managed, bothModels) == sourceRoot &&
            ModelLibraryView.ResolveAssignedModelFolder(null, managed, bothModels) == managed,
            "The model shortcut should keep using the saved folder or the managed folder when no model is assigned.");

        var truncated = Path.Combine(root, "truncated.gguf");
        WriteModel(truncated, payloadBytes: 128, truncate: true);
        Require(ModelLibrary.Inspect(truncated).State == LocalModelState.Incomplete,
            "Inventory should detect a truncated tensor payload.");
        var corrupt = Path.Combine(root, "corrupt.gguf");
        File.WriteAllText(corrupt, "this file has a .gguf extension and no GGUF header");
        Require(ModelLibrary.Inspect(corrupt).State == LocalModelState.Corrupted,
            "Inventory should reject a fake GGUF.");
        var missing = Path.Combine(root, "missing.gguf");
        Require(ModelLibrary.Inspect(missing).State == LocalModelState.Missing, "A disconnected reference should remain visible.");

        var renamedEmbedding = Path.Combine(root, "ordinary-chat-name.gguf");
        WriteModel(renamedEmbedding, 32, architecture: "bert");
        var vision = Path.Combine(root, "camera.gguf");
        WriteModel(vision, 32, architecture: "llama", name: "SmolVLM 256M Instruct");
        var projector = Path.Combine(root, "camera-projector.gguf");
        WriteModel(projector, 32, architecture: "clip", name: "SmolVLM 256M Instruct", tensor: "mm.model.fc.weight");
        var otherProjector = Path.Combine(root, "other-projector.gguf");
        WriteModel(otherProjector, 32, architecture: "clip", name: "SmolVLM 500M Instruct", tensor: "mm.model.fc.weight");
        Require(ModelLibrary.CanAssignTextModel(source) && !ModelLibrary.CanAssignTextModel(renamedEmbedding) &&
            !ModelLibrary.CanAssignTextModel(projector) && !ModelLibrary.CanAssignTextModel(truncated),
            "Text assignments should show available text models and exclude embedding, projector and truncated files.");
        Require(ModelLibrary.AssignmentError(source, ModelAssignment.Vision, projector) is not null &&
            ModelLibrary.AssignmentError(vision, ModelAssignment.Vision, projector) is null &&
            ModelLibrary.AssignmentError(projector, ModelAssignment.Projector, vision) is null &&
            ModelLibrary.AssignmentError(otherProjector, ModelAssignment.Projector, vision) is not null,
            "Vision and projector assignments should classify their files and check identifiable model variants.");

        var data = Path.Combine(root, "data");
        var library = new ModelLibrary(data);
        library.AddRoot(Path.Combine(root, "publisher"));
        var scan = new ModelLibrary(data).Scan([source, missing]);
        Require(scan.Models.Count == 2 && scan.Models.Any(item => item.Path == source && item.State == LocalModelState.Available),
            "A persisted, nested library root should resolve its models without duplicating registered links.");
        library.SetDiscoverable(source, false);
        Require(new ModelLibrary(data).Scan([]).Models.Count == 0,
            "A model removed from the picker should stay removed after a rescan of its folder.");
        library.SetDiscoverable(source, true);

        var catalogFile = Path.Combine(root, "catalog.json");
        File.WriteAllText(catalogFile, """
            [{"name":"Offline test model","publisher":"Local publisher","version":"1","fileName":"starter.gguf",
              "role":"Chat","quantization":"F32","sizeBytes":3145952,"license":"MIT","cacheBytesPerToken":4096}]
            """);
        Require(library.ImportCatalog(catalogFile) == 1, "A local catalog JSON should be readable without a connection.");
        var catalog = new ModelLibrary(data).Catalog;
        Require(catalog.Any(item => item.Name == "Offline test model") &&
            catalog.Any(item => item.FileName == "qwen2.5-0.5b-instruct-q4_k_m.gguf" && item.Sha256 is { Length: 64 }),
            "Imported entries and the checksum-pinned starter should both be available after restart.");
        if (Environment.GetEnvironmentVariable("ARCANUM_MODEL_LIBRARY_REFERENCE") is { } reference)
        {
            var starter = ModelLibrary.Inspect(reference);
            Require(starter.State == LocalModelState.Available && starter.Quantization == "Q4_K_M" && starter.Architecture == "qwen2",
                "The reference Qwen artifact should pass the same validation as a library model. " + starter.StatusDetail);
        }

        var transfer = library.QueueCopy(source);
        using var pause = new CancellationTokenSource();
        transfer = await library.RunCopyAsync(transfer.Id, new InlineProgress<ModelCopyProgress>(progress =>
        {
            if (progress.BytesCopied > 0 && progress.BytesCopied < progress.TotalBytes)
                pause.Cancel();
        }), pause.Token);
        Require(transfer.State == ModelCopyState.Paused && !File.Exists(transfer.DestinationPath) && transfer.BytesCopied > 0,
            "Pausing should keep the staged prefix while keeping the model out of the inventory.");

        var reopened = new ModelLibrary(data);
        var resumed = await reopened.RunCopyAsync(transfer.Id, null, CancellationToken.None);
        Require(resumed.State == ModelCopyState.Completed &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(File.ReadAllBytes(source)),
                SHA256.HashData(File.ReadAllBytes(resumed.DestinationPath))),
            "Resume after restart should publish a verified copy.");
        reopened.ChangeManagedFolder(Path.Combine(data, "Relocated models"));
        Require(new ModelLibrary(data).Scan([]).Models.Any(item => item.Path == resumed.DestinationPath),
            "Changing the managed folder should retain models installed to the earlier folder.");
        reopened.ClearFinished();
        Require(new ModelLibrary(data).Transfers.Count == 0 && File.Exists(resumed.DestinationPath),
            "Clearing transfer history should preserve installed model files.");

        var changed = reopened.QueueCopy(source);
        File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(1));
        changed = await reopened.RunCopyAsync(changed.Id, null, CancellationToken.None);
        Require(changed.State == ModelCopyState.Failed && !File.Exists(changed.DestinationPath),
            "A source modified before retry should remain out of the installed inventory.");
        reopened.CancelCopy(changed.Id);
        Require(new ModelLibrary(data).Transfers.Single().State == ModelCopyState.Cancelled,
            "Cancelling a failed transfer should persist its cancelled state.");

        var mismatch = reopened.QueueCopy(source, expectedSha256: new string('0', 64));
        mismatch = await reopened.RunCopyAsync(mismatch.Id, null, CancellationToken.None);
        Require(mismatch.State == ModelCopyState.Failed && !File.Exists(mismatch.DestinationPath),
            "A local file that fails the publisher checksum should be kept out of the library.");

        await CheckHubAsync(root, File.ReadAllBytes(source));
    }

    private static async Task CheckHubAsync(string root, byte[] bytes)
    {
        using var transport = new HubFixture(bytes);
        using var client = new HttpClient(transport);
        var hub = new HuggingFaceCatalog(client);
        var firstPage = await hub.ListAsync("test model", null, CancellationToken.None);
        Require(firstPage.Repositories.SequenceEqual(new[] { "Test/chat-GGUF" }) && firstPage.NextPage is not null,
            "The first Hub page should preserve repository order, remove duplicates, and expose continuation.");
        var secondPage = await hub.ListAsync("test model", firstPage.NextPage, CancellationToken.None);
        Require(secondPage.Repositories.SequenceEqual(new[] { "Test/next-GGUF" }) && secondPage.NextPage is null,
            "The next page should retain the query and reject off-origin continuation links.");
        var entries = await hub.SearchAsync("test model", CancellationToken.None);
        var standalones = entries.Where(entry => entry.Kind == GgufKind.Standalone).ToArray();
        Require(standalones.Length == 2 && entries.Any(entry => entry.Kind == GgufKind.Projector) &&
            entries.Any(entry => entry.Kind == GgufKind.Adapter) && entries.Any(entry => entry.Kind == GgufKind.Calibration) &&
            entries.Any(entry => entry.Kind == GgufKind.Shard) && entries.Any(entry => entry.Kind == GgufKind.Unverified),
            "Hub details should identify standalone weights and retain the distinct companion file types.");
        Require(entries.Count(entry => entry.Kind == GgufKind.Auxiliary) == 3 &&
            entries.Count(entry => entry.Kind == GgufKind.OtherModel) == 2 &&
            entries.Any(entry => entry.Kind == GgufKind.OtherModel && entry.FileName == "test-model-router-download-F16.gguf"),
            "Draft heads, audio support files, and tiny test models must stay out of the standalone catalog.");
        var abliteratedTerms = new[] { "abliterated", "abliteration", "abliterant", "obliterated", "obliteration",
            "obliterant", "obliteratus", "uncensored", "explicit" };
        Require(standalones.All(entry => entry.IsAbliterated) && !entries.Any(entry => !entry.IsStandalone && entry.IsAbliterated) &&
            abliteratedTerms.All(term => ModelCatalogEntry.MatchesAbliterationTerm($"name_{term.ToUpperInvariant()}-GGUF")) &&
            !ModelCatalogEntry.MatchesAbliterationTerm("explicitness"), "The grouping should match keyword labels and only include standalones.");
        var entry = standalones.First();
        Require(entry.Remote is { } && entry.SizeBytes == bytes.Length && entry.Quantization == "Q4_K_M",
            "Hub search should keep the standalone variant with exact byte size.");
        Require((await hub.SearchAsync("https://huggingface.co/Test/chat-GGUF/blob/main/chat-Q4_K_M.gguf", CancellationToken.None))
            .Single().Remote == entry.Remote, "A pasted file link should resolve to the same pinned revision.");
        var data = Path.Combine(root, "hub");
        var library = new ModelLibrary(data, client);
        Require(ModelLibrary.PracticalRepositories.Count == 6 && ModelLibrary.PopularRepositories.Count == 26 &&
            ModelLibrary.PracticalRepositories.Concat(ModelLibrary.PopularRepositories).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 32 &&
            ModelLibrary.PopularRepositories.All(repository => !ModelCatalogEntry.MatchesAbliterationTerm(repository)) &&
            ModelLibrary.AbliteratedRepositories.All(ModelCatalogEntry.MatchesAbliterationTerm),
            "Explore should start with six practical picks and 26 unique popular listings.");
        Require(ModelLibrary.PopularRepositories[4] == "Amazon-FMR/Ergo" && library.Catalog.Any(item =>
            item.Name == "Ergo" && item.SizeBytes == 626_000_000_000L && !item.IsStandalone && item.Remote is null),
            "Ergo should be the fifth popular listing and should provide publisher metadata without a GGUF download.");
        Require(library.Catalog.Any(item => item.StarterRepository == "LiquidAI/LFM2.5-350M-GGUF" && item.IsStandalone &&
            item.SizeBytes == 229_312_224 && item.Sha256 == "7e6f72643caafc9a68256686638c4d7916f2cec76d1df478d4c3ddcd95a6aed4"),
            "The new practical pick should provide the publisher's verified GGUF size and hash.");
        library.ReplaceHubRepository("Test/chat-GGUF", entries);
        library = new ModelLibrary(data, client);
        Require(library.Catalog.Any(item => item.Remote == entry.Remote), "Cached Hub metadata should survive restart.");
        library.ReplaceHubRepository("Test/chat-GGUF", [entry]);
        var reopened = new ModelLibrary(data, client);
        Require(reopened.Catalog.Count(item => item.Remote?.Repository == "Test/chat-GGUF") == 1,
            "A repository refresh must remove stale quantizations from the offline cache.");
        var legacy = entry with { Remote = entry.Remote! with { Path = "MTP/model-Q4_K_M.gguf" } };
        library.ReplaceHubRepository("Test/chat-GGUF", [entry, legacy]);
        Require(new ModelLibrary(data, client).Catalog.Any(item => item.Remote == legacy.Remote && item.Kind == GgufKind.Auxiliary),
            "A cached draft head previously classified as standalone should be rechecked." );
        var job = library.QueueDownload(entry.Remote!);
        using var pause = new CancellationTokenSource();
        var paused = await library.RunCopyAsync(job.Id, new InlineProgress<ModelCopyProgress>(progress =>
        {
            if (progress.State == ModelCopyState.Copying && progress.BytesCopied > 0)
                pause.Cancel();
        }), pause.Token);
        Require(paused.State == ModelCopyState.Paused && paused.BytesCopied > 0 && !File.Exists(paused.DestinationPath),
            "A paused download must remain staged.");
        library = new ModelLibrary(data, client);
        var completed = await library.RunCopyAsync(job.Id, null, CancellationToken.None);
        Require(completed.State == ModelCopyState.Completed && transport.ResumeOffset == paused.BytesCopied &&
            File.ReadAllBytes(completed.DestinationPath).SequenceEqual(bytes), "The pinned download must resume, verify, and publish.");
        var invalid = library.QueueDownload(entry.Remote! with { Sha256 = new string('0', 64) });
        invalid = await library.RunCopyAsync(invalid.Id, null, CancellationToken.None);
        Require(invalid.State == ModelCopyState.Failed && !File.Exists(invalid.DestinationPath),
            "A remote digest mismatch must never publish a model.");
        Console.WriteLine("Hugging Face search, pinned file lookup, cached catalog, download resume, and SHA-256 rejection passed.");
    }

    internal sealed class HubFixture(byte[] file) : HttpMessageHandler
    {
        private static readonly string Revision = new('a', 40);
        public long? ResumeOffset { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models")
            {
                var query = request.RequestUri.Query;
                Require(query.Contains("search=test%20model", StringComparison.Ordinal), "Hub paging must preserve the search text.");
                var more = query.Contains("cursor=next", StringComparison.Ordinal);
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(more ? "[{\"id\":\"Test/next-GGUF\"}]" :
                        "[{\"id\":\"Test/chat-GGUF\"},{\"id\":\"Test/chat-GGUF\"}]")
                };
                response.Headers.Add("Link", more ? "<https://example.com/api/models>; rel=\"next\"" :
                    "<https://huggingface.co/api/models?search=test%20model&cursor=next>; rel=\"next\"");
                return Task.FromResult(response);
            }
            if (path.StartsWith("/api/models/Test/chat-GGUF", StringComparison.Ordinal))
                return Reply(new StringContent(JsonSerializer.Serialize(new
                {
                    sha = Revision, gated = false, pipeline_tag = "text-generation", tags = new[] { "license:mit", "abliteration" },
                    siblings = new[] { Variant("chat-Q4_K_M.gguf"), Variant("chat-Q5_K_M.gguf"), Variant("chat-00001-of-00002.gguf"),
                        Variant("mmproj-chat.gguf"), Variant("chat-mmproj.gguf"), Variant("calibration.imatrix.gguf"),
                        Variant("unmarked.gguf"), Variant("unknown.gguf"), Variant("MTP/model-Q4_K_M.gguf"),
                        Variant("tokenizer-model-Q4_0.gguf"), Variant("vocoder-model-Q8_0.gguf"), Variant("tinyllamas/stories260K.gguf"),
                        Variant("test-model-router-download-F16.gguf") }
                })));
            if (request.Headers.Range?.Ranges.Single() is { From: 0, To: { } end })
            {
                Require(end < 256 * 1024, "Classifying a GGUF should request only a bounded prefix.");
                var header = path.EndsWith("/unmarked.gguf", StringComparison.Ordinal) ? GgufHeader("qwen2", "adapter") :
                    path.EndsWith("/unknown.gguf", StringComparison.Ordinal) ? [] : file;
                var count = (int)Math.Min(end + 1, header.Length);
                if (count == 0)
                    return Reply(new ByteArrayContent([]), HttpStatusCode.RequestedRangeNotSatisfiable);
                var prefix = new ByteArrayContent(header, 0, count);
                prefix.Headers.ContentRange = new ContentRangeHeaderValue(0, count - 1, file.Length);
                return Reply(prefix, HttpStatusCode.PartialContent);
            }
            if (path != $"/Test/chat-GGUF/resolve/{Revision}/chat-Q4_K_M.gguf")
                throw new InvalidOperationException("Unexpected Hub path " + path);
            var offset = request.Headers.Range?.Ranges.Single().From;
            ResumeOffset = offset ?? ResumeOffset;
            var start = (int)(offset ?? 0);
            var content = new ByteArrayContent(file, start, file.Length - start);
            if (offset.HasValue)
                content.Headers.ContentRange = new ContentRangeHeaderValue(start, file.Length - 1, file.Length);
            return Reply(content, offset.HasValue ? HttpStatusCode.PartialContent : HttpStatusCode.OK);
        }

        private object Variant(string name) => new
        {
            rfilename = name, size = file.Length, lfs = new { sha256 = Convert.ToHexString(SHA256.HashData(file)) }
        };

        private static Task<HttpResponseMessage> Reply(HttpContent content, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = content });
    }

    internal static byte[] GgufHeader(string architecture, string type)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("GGUF"u8);
            writer.Write(3u);
            writer.Write(8ul);
            writer.Write(2ul);
            WriteString(writer, "general.architecture");
            writer.Write(8u);
            WriteString(writer, architecture);
            WriteString(writer, "general.type");
            writer.Write(8u);
            WriteString(writer, type);
        }
        return stream.ToArray();
    }

    internal static void WriteModel(string path, int payloadBytes, bool truncate = false,
        string architecture = "qwen2", string name = "Test Chat", string tensor = "token_embd.weight",
        (string Key, uint Value)? metadata = null, string? secondTensor = null)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("GGUF"u8);
        writer.Write(3u);
        writer.Write(secondTensor is null ? 1ul : 2ul);
        writer.Write(metadata is null ? 4ul : 5ul);
        WriteString(writer, "general.name");
        writer.Write(8u);
        WriteString(writer, name);
        WriteString(writer, "general.architecture");
        writer.Write(8u);
        WriteString(writer, architecture);
        WriteString(writer, "general.file_type");
        writer.Write(4u);
        writer.Write(0u);
        WriteString(writer, architecture + ".context_length");
        writer.Write(4u);
        writer.Write(4096u);
        if (metadata is { } field)
        {
            WriteString(writer, field.Key);
            writer.Write(4u);
            writer.Write(field.Value);
        }
        WriteTensor(tensor, payloadBytes, 0);
        if (secondTensor is not null)
            WriteTensor(secondTensor, 32, (ulong)payloadBytes);
        var start = (writer.BaseStream.Position + 31) / 32 * 32;
        writer.BaseStream.SetLength(start + payloadBytes + (secondTensor is null ? 0 : 32) - (truncate ? 16 : 0));

        void WriteTensor(string tensorName, int bytes, ulong offset)
        {
            WriteString(writer, tensorName);
            writer.Write(1u);
            writer.Write((ulong)bytes / sizeof(float));
            writer.Write(0u);
            writer.Write(offset);
        }
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((ulong)bytes.Length);
        writer.Write(bytes);
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
