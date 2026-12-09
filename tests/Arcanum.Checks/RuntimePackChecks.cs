using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Arcanum.LocalServices;

internal static class RuntimePackChecks
{
    internal static async Task RunAsync(string directory)
    {
        var sandbox = Path.Combine(directory, "runtime pack checks");
        var bundled = Path.Combine(sandbox, "bundled");
        var installed = Path.Combine(sandbox, "installed");
        var source = Path.Combine(sandbox, "package");
        Directory.CreateDirectory(source);
        var payload = Path.Combine(source, "llama-server.exe");
        await File.WriteAllTextAsync(payload, "runtime integrity fixture");
        var checksum = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(payload)));
        var manifestPath = Path.Combine(source, "runtime-pack.json");
        await WriteManifestAsync(checksum, "llama-server.exe");

        var manager = new RuntimePackManager(bundled, installed);
        var imported = await manager.ImportAsync(manifestPath, CancellationToken.None);
        Require(imported.Verified && !imported.Tested && !imported.Active, "Import stages only a verified pack.");
        Require(manager.ResolveRuntimeRoot(ComputeBackend.Cpu) == bundled, "Staging preserves the bundled worker.");
        await RejectAsync(() => manager.ActivateAsync(imported.Id, (_, _) => Task.FromResult(true),
            CancellationToken.None), "Activate requires a compatible smoke test.");

        var reloaded = new RuntimePackManager(bundled, installed);
        Require(reloaded.List().Single(pack => !pack.Bundled).Id == imported.Id, "Staged pack survives restart.");
        var stagedWorker = Directory.GetFiles(installed, "llama-server.exe", SearchOption.AllDirectories).Single();
        var extraFile = Path.Combine(Path.GetDirectoryName(stagedWorker)!, "unexpected.dll");
        await File.WriteAllTextAsync(extraFile, "unlisted file");
        await RejectAsync(() => reloaded.VerifyAsync(imported.Id, CancellationToken.None), "Verify rejects unlisted files.");
        File.Delete(extraFile);
        await reloaded.VerifyAsync(imported.Id, CancellationToken.None);
        await File.WriteAllTextAsync(stagedWorker, "corrupted");
        await RejectAsync(() => reloaded.VerifyAsync(imported.Id, CancellationToken.None), "Verify rejects changes.");
        Require(!reloaded.List().Single(pack => !pack.Bundled).Verified, "Failed verification clears eligibility.");
        reloaded.Remove(imported.Id);
        Require(!reloaded.List().Any(pack => !pack.Bundled), "Removal clears the staged pack.");

        await WriteManifestAsync(new string('0', 64), "llama-server.exe");
        await RejectAsync(() => manager.ImportAsync(manifestPath, CancellationToken.None), "Import rejects corrupt downloads.");
        await WriteManifestAsync(checksum, "../llama-server.exe");
        await RejectAsync(() => manager.ImportAsync(manifestPath, CancellationToken.None), "Import rejects traversal.");
        Require(!manager.List().Any(pack => !pack.Bundled), "Failed imports never publish a pack.");
        await CheckOfficialUpdatesAsync(manager);

        Task WriteManifestAsync(string hash, string name) => File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, version = "Test 1", backend = "Cpu", platform = "win-x64",
            origin = "Local test", releaseNotes = "Fixture", files = new[] { new { name, sha256 = hash } }
        }));
    }

    private static async Task CheckOfficialUpdatesAsync(RuntimePackManager manager)
    {
        var january = new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero);
        Require(!RuntimePackManager.IsUpdateDue(january, january.AddDays(6), monthly: false) &&
            RuntimePackManager.IsUpdateDue(january, january.AddDays(7), monthly: false), "Weekly updates wait seven days.");
        Require(!RuntimePackManager.IsUpdateDue(january, january.AddDays(27), monthly: true) &&
            RuntimePackManager.IsUpdateDue(january, january.AddMonths(1), monthly: true), "Monthly updates use a calendar month.");
        const string repository = "https://github.com/ggml-org/llama.cpp/releases/download/";
        const string build = "b14000";
        var pointer = System.Text.Encoding.UTF8.GetBytes(build + "\n");
        var archive = MakeArchive();
        var filename = $"llama-{build}-bin-win-cpu-x64.zip";
        var files = new Dictionary<string, byte[]>
        {
            ["https://api.github.com/repos/ggml-org/llama.cpp/releases/latest"] =
                JsonSerializer.SerializeToUtf8Bytes(new { tag_name = "v2.0.0", assets = new[] { Asset("nightly-tag.txt", "v2.0.0", pointer) } }),
            ["https://api.github.com/repos/ggml-org/llama.cpp/releases/tags/" + build] =
                JsonSerializer.SerializeToUtf8Bytes(new { tag_name = build, assets = new[] { Asset(filename, build, archive) } }),
            [repository + "v2.0.0/nightly-tag.txt"] = pointer,
            [repository + build + "/" + filename] = archive
        };
        using var http = new HttpClient(new FixtureHttp(files));
        var update = await manager.CheckForUpdateAsync(http, ComputeBackend.Cpu, default);
        Require(update?.Build == build, "The stable release pointer selects the matching Windows CPU artifact.");
        var staged = await manager.DownloadUpdateAsync(http, update!, default);
        Require(staged.Version == build && staged.Verified && !staged.Active && !staged.Tested,
            "A verified download installs as a staged pack before smoke testing.");
        Require((await manager.DownloadUpdateAsync(http, update!, default)).Id == staged.Id,
            "A retry reuses an intact installed copy.");
        files[repository + build + "/" + filename] = new byte[archive.Length];
        await RejectAsync(() => manager.DownloadUpdateAsync(http, update! with { Sha256 = new string('0', 64) }, default),
            "A mismatched archive never installs.");
        Require(!manager.List().Any(pack => pack.Active && !pack.Bundled), "Downloading preserves the active runtime.");

        static object Asset(string name, string tag, byte[] response) =>
            new { name, size = response.Length, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(response)),
                browser_download_url = repository + tag + "/" + name };

        static byte[] MakeArchive()
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var stream = new StreamWriter(zip.CreateEntry("llama-server.exe").Open());
                stream.Write("worker fixture");
            }
            return bytes.ToArray();
        }
    }

    private sealed class FixtureHttp(IReadOnlyDictionary<string, byte[]> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(responses.TryGetValue(request.RequestUri!.AbsoluteUri, out var bytes)
                ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.NotFound)
            {
                Content = new ByteArrayContent(bytes ?? [])
            });
    }

    internal static async Task RunHardwareAsync(string bundled, string model, string scratch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var source = Path.Combine(scratch, "cpu pack");
        Directory.CreateDirectory(source);
        var files = new List<object>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(bundled, "cpu")))
        {
            var name = Path.GetFileName(path);
            File.Copy(path, Path.Combine(source, name));
            await using var stream = File.OpenRead(path);
            files.Add(new { name, sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) });
        }
        var manifest = Path.Combine(source, RuntimePackManager.ManifestName);
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, platform = "win-x64", backend = "Cpu", version = "Verification build",
            origin = "Bundled CPU test copy", files
        }), token);
        var storage = Path.Combine(scratch, "installed");
        var manager = new RuntimePackManager(bundled, storage);
        var pack = await manager.ImportAsync(manifest, token);
        var cpu = await manager.TestAsync(pack.Id, model, null, token);
        ValidateMeasurement(cpu);

        var rejected = 0;
        await RejectAsync(() => manager.ActivateAsync(pack.Id, (_, _) => Task.FromResult(++rejected > 1), token),
            "A failed model reload rejects activation.");
        Require(rejected == 2 && manager.GetActivePack(ComputeBackend.Cpu).Bundled,
            "A failed activation attempts to restore the previous runtime.");

        await manager.ActivateAsync(pack.Id, LoadActiveWorker, token);
        Require(new RuntimePackManager(bundled, storage).GetActivePack(ComputeBackend.Cpu).Id == pack.Id,
            "Activation survives reopening.");
        await RejectAsync(() => Task.Run(() => manager.Remove(pack.Id), token), "Removal rejects the active pack.");

        await manager.RollBackAsync(ComputeBackend.Cpu, LoadActiveWorker, token);
        Require(manager.GetActivePack(ComputeBackend.Cpu).Bundled, "Rollback brings back the bundled worker.");
        await RejectAsync(() => Task.Run(() => manager.Remove(pack.Id), token), "Removal rejects the fallback pack.");

        var vulkan = await RuntimeBenchmark.MeasureAsync(bundled, model, ComputeBackend.Vulkan, "b12977", null, token);
        ValidateMeasurement(vulkan);
        Console.WriteLine($"CPU benchmark: {cpu.Device}, {cpu.Quantization}, {cpu.RuntimeVersion}; " +
            $"{cpu.PromptTokensPerSecond:F1} prompt tok/s and {cpu.GenerationTokensPerSecond:F1} generation tok/s.");
        Console.WriteLine($"Vulkan benchmark: {vulkan.Device}, {vulkan.Quantization}, {vulkan.RuntimeVersion}; " +
            $"{vulkan.PromptTokensPerSecond:F1} prompt tok/s and {vulkan.GenerationTokensPerSecond:F1} generation tok/s.");
        Console.WriteLine("Staged import, activation, failed activation recovery, restart and rollback checks passed.");

        async Task<bool> LoadActiveWorker(ComputeBackend backend, CancellationToken cancellationToken)
        {
            var runtime = await manager.ResolveRuntimeRootAsync(backend, cancellationToken);
            await using var worker = await LlamaWorker.StartAsync(runtime, model, backend, cancellationToken);
            return worker.IsAlive;
        }

        static void ValidateMeasurement(RuntimeBenchmarkResult measurement)
        {
            Require(measurement is { PromptTokens: > 0, PromptTokensPerSecond: > 0, GeneratedTokens: 64,
                GenerationTokensPerSecond: > 0, FirstTokenSeconds: > 0, RuntimeVersion: "b12977-1579b0254" },
                "The fixed workload reports first-token latency, real token rates, and the worker's exact build.");
            var csv = measurement.ToCsv().Split('\n');
            Require(csv[0].EndsWith(",first_token_seconds", StringComparison.Ordinal) &&
                csv[1].EndsWith("," + measurement.FirstTokenSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal), "CSV exports the measured first-token latency.");
            Require(measurement.Quantization != "Unavailable", "The worker reports reference model quantization.");
        }
    }

    private static async Task RejectAsync(Func<Task> operation, string message)
    {
        try
        {
            await operation();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
