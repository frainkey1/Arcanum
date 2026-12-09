using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record RuntimePackInfo(
    string Id, ComputeBackend Backend, string Version, string Origin, string ReleaseNotes, long Bytes,
    bool Bundled, bool Installed, bool Active, bool Rollback, bool Verified, bool Tested, string? TestedDevice);

public sealed partial class RuntimePackManager(string bundledRoot, string storageRoot)
{
    public const string ManifestName = "runtime-pack.json";
    private const string Bundled = "bundled";
    private const string BundledVersion = "b12977";
    private const string ReceiptName = "verification.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<ComputeBackend>(allowIntegerValues: false) }
    };
    private readonly string bundledRoot = Path.GetFullPath(bundledRoot);
    private readonly string storageRoot = Path.GetFullPath(storageRoot);
    private readonly SemaphoreSlim operations = new(1);
    private string StateFile => Path.Combine(storageRoot, "active.json");

    public long? AvailableBytes()
    {
        try { return new DriveInfo(Path.GetPathRoot(storageRoot)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<RuntimePackInfo> List()
    {
        var state = ReadState();
        var packs = Enum.GetValues<ComputeBackend>().Select(backend =>
        {
            var directory = Path.Combine(bundledRoot, BackendFolder(backend));
            var present = File.Exists(Path.Combine(directory, "llama-server.exe"));
            return new RuntimePackInfo(Bundled, backend, BundledVersion, "Bundled llama.cpp", "", FolderSize(directory),
                true, present, GetSelection(state, backend).Active == Bundled,
                GetSelection(state, backend).Previous == Bundled, present, false, null);
        }).ToList();
        if (Directory.Exists(storageRoot))
        {
            EnsureOrdinaryEntry(storageRoot, directory: true);
            foreach (var path in Directory.EnumerateDirectories(storageRoot).Order(StringComparer.OrdinalIgnoreCase))
            {
                var id = Path.GetFileName(path);
                if (!PackIdPattern().IsMatch(id))
                    continue;
                try { packs.Add(Describe(id, ReadInstalledManifest(path), state)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                    or InvalidDataException)
                {
                    var backend = id.StartsWith("cpu-", StringComparison.Ordinal) ? ComputeBackend.Cpu : ComputeBackend.Vulkan;
                    packs.Add(UnavailablePack(id, backend, "Unreadable pack", GetSelection(state, backend)));
                }
            }
        }
        foreach (var backend in Enum.GetValues<ComputeBackend>())
        {
            var selection = GetSelection(state, backend);
            foreach (var id in new[] { selection.Active, selection.Previous }.OfType<string>().Distinct())
                if (!packs.Any(pack => pack.Id == id && pack.Backend == backend))
                    packs.Add(UnavailablePack(id, backend, "Missing pack", selection));
        }
        return packs;
    }

    public RuntimePackInfo GetActivePack(ComputeBackend backend) => List().Single(pack => pack.Backend == backend && pack.Active);

    private static RuntimePackInfo UnavailablePack(string id, ComputeBackend backend, string label, Selection selection) =>
        new(id, backend, label, "", "", 0, false, false, selection.Active == id, selection.Previous == id, false, false, null);

    public string ResolveRuntimeRoot(ComputeBackend backend)
    {
        var id = GetSelection(ReadState(), backend).Active;
        return id == Bundled ? bundledRoot : PackDirectory(id);
    }

    public async Task<string> ResolveRuntimeRootAsync(ComputeBackend backend, CancellationToken token)
    {
        var id = GetSelection(ReadState(), backend).Active;
        if (id == Bundled)
            return bundledRoot;
        var path = PackDirectory(id);
        var manifest = ReadInstalledManifest(path);
        if (manifest.Backend != backend || ReadReceipt(path) is not { TestedAt: not null })
            throw new InvalidDataException("The active runtime pack needs verification and a smoke test. Open Runtime Packs to recover.");
        await VerifyPayloadAsync(path, manifest, token).ConfigureAwait(false);
        return path;
    }

    public async Task<RuntimePackInfo> InspectAsync(string manifestPath, CancellationToken token)
    {
        var manifest = await ReadManifestAsync(manifestPath, token).ConfigureAwait(false);
        return new(ManifestId(manifest), manifest.Backend, manifest.Version, manifest.Origin, manifest.ReleaseNotes,
            PackageSize(Path.GetDirectoryName(Path.GetFullPath(manifestPath))!, manifest), false, false, false, false,
            false, false, null);
    }

    public async Task<RuntimePackInfo> ImportAsync(string manifestPath, CancellationToken token,
        IProgress<double>? progress = null)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        string? staging = null;
        try
        {
            var manifest = await ReadManifestAsync(manifestPath, token).ConfigureAwait(false);
            var source = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
            EnsureOrdinaryEntry(source, directory: true);
            var bytes = PackageSize(source, manifest);
            Directory.CreateDirectory(storageRoot);
            EnsureOrdinaryEntry(storageRoot, directory: true);
            if (AvailableBytes() is { } available && available < bytes)
                throw new IOException("There is not enough free space to import this runtime pack.");

            var id = ManifestId(manifest);
            var target = PackDirectory(id);
            if (Directory.Exists(target))
                throw new InvalidOperationException("This runtime pack is already installed.");
            staging = Path.Combine(storageRoot, $".import-{Guid.NewGuid():N}");
            var payload = Path.Combine(staging, BackendFolder(manifest.Backend));
            Directory.CreateDirectory(payload);
            long copied = 0;
            var lastPercentage = 0;
            foreach (var file in manifest.Files)
            {
                await CopyAndCheckAsync(Path.Combine(source, file.Name), Path.Combine(payload, file.Name),
                    file.Sha256, token, count =>
                    {
                        copied += count;
                        var percentage = (int)Math.Min(100, 100.0 * copied / Math.Max(1, bytes));
                        if (percentage > lastPercentage)
                        {
                            lastPercentage = percentage;
                            progress?.Report(percentage / 100.0);
                        }
                    }).ConfigureAwait(false);
            }
            await File.WriteAllTextAsync(Path.Combine(staging, ManifestName), JsonSerializer.Serialize(manifest, Json), token)
                .ConfigureAwait(false);
            WriteAtomic(Path.Combine(staging, ReceiptName), new VerificationReceipt(DateTimeOffset.UtcNow, null, null));
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
            staging = null;
            return Describe(id, manifest, ReadState());
        }
        finally
        {
            try
            {
                if (staging is not null && Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            finally { operations.Release(); }
        }
    }

    public async Task VerifyAsync(string id, CancellationToken token)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try { await VerifyInstalledAsync(id, token).ConfigureAwait(false); }
        finally { operations.Release(); }
    }

    public async Task<RuntimeBenchmarkResult> TestAsync(string id, string modelPath, string? vulkanDevice,
        CancellationToken token)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var manifest = await VerifyInstalledAsync(id, token).ConfigureAwait(false);
            var path = PackDirectory(id);
            var device = manifest.Backend == ComputeBackend.Vulkan ? vulkanDevice : null;
            var receipt = ReadReceipt(path)!;
            var result = await RuntimeBenchmark.MeasureAsync(path, modelPath, manifest.Backend,
                manifest.Version, device, token).ConfigureAwait(false);
            WriteAtomic(Path.Combine(path, ReceiptName), receipt with { TestedAt = DateTimeOffset.UtcNow, Device = result.Device });
            return result;
        }
        finally { operations.Release(); }
    }

    public async Task ActivateAsync(string id, Func<ComputeBackend, CancellationToken, Task<bool>> reload,
        CancellationToken token)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var manifest = await VerifyInstalledAsync(id, token).ConfigureAwait(false);
            if (ReadReceipt(PackDirectory(id)) is not { TestedAt: not null })
                throw new InvalidOperationException("Run a compatible smoke test before activating this pack.");
            var state = ReadState();
            var selection = GetSelection(state, manifest.Backend);
            if (selection.Active != id)
                await SwitchAsync(state, manifest.Backend, id, reload, token).ConfigureAwait(false);
        }
        finally { operations.Release(); }
    }

    public async Task RollBackAsync(ComputeBackend backend, Func<ComputeBackend, CancellationToken, Task<bool>> reload,
        CancellationToken token)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var state = ReadState();
            var previous = GetSelection(state, backend).Previous
                ?? throw new InvalidOperationException("There is no previous runtime pack for this backend.");
            if (previous == Bundled)
            {
                if (!File.Exists(Path.Combine(bundledRoot, BackendFolder(backend), "llama-server.exe")))
                    throw new FileNotFoundException("The bundled runtime is missing. Repair the Arcanum installation.");
            }
            else
            {
                var manifest = await VerifyInstalledAsync(previous, token).ConfigureAwait(false);
                if (manifest.Backend != backend || ReadReceipt(PackDirectory(previous)) is not { TestedAt: not null })
                    throw new InvalidOperationException("Verify and test the previous runtime pack before restoring it.");
            }
            await SwitchAsync(state, backend, previous, reload, token).ConfigureAwait(false);
        }
        finally { operations.Release(); }
    }

    public void Remove(string id)
    {
        if (!operations.Wait(0))
            throw new InvalidOperationException("Wait for the current runtime operation.");
        try
        {
            var target = PackDirectory(id);
            var state = ReadState();
            if (Enum.GetValues<ComputeBackend>().Select(backend => GetSelection(state, backend))
                .Any(selection => selection.Active == id || selection.Previous == id))
                throw new InvalidOperationException("The active and rollback packs are kept for recovery.");
            if (Directory.Exists(target))
            {
                EnsureOrdinaryEntry(storageRoot, directory: true);
                EnsureOrdinaryEntry(target, directory: true);
                Directory.Delete(target, recursive: true);
            }
        }
        finally { operations.Release(); }
    }

    private async Task SwitchAsync(ActiveState state, ComputeBackend backend, string candidate,
        Func<ComputeBackend, CancellationToken, Task<bool>> reload, CancellationToken token)
    {
        var selection = GetSelection(state, backend);
        var replacement = new Selection(candidate, selection.Active);
        var updated = backend == ComputeBackend.Cpu ? state with { Cpu = replacement } : state with { Vulkan = replacement };
        token.ThrowIfCancellationRequested();
        WriteAtomic(StateFile, updated);
        try
        {
            if (!await reload(backend, token).ConfigureAwait(false))
                throw new InvalidOperationException("The model did not load with this runtime pack.");
        }
        catch
        {
            WriteAtomic(StateFile, state);
            if (!await reload(backend, CancellationToken.None).ConfigureAwait(false))
                throw new InvalidOperationException("The earlier runtime selection was restored. Retry loading the model in Runtime Diagnostics.");
            throw;
        }
    }

    private async Task<PackManifest> VerifyInstalledAsync(string id, CancellationToken token)
    {
        var path = PackDirectory(id);
        var manifest = ReadInstalledManifest(path);
        var receipt = ReadReceipt(path);
        try { await VerifyPayloadAsync(path, manifest, token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            File.Delete(Path.Combine(path, ReceiptName));
            throw;
        }
        WriteAtomic(Path.Combine(path, ReceiptName), new VerificationReceipt(DateTimeOffset.UtcNow,
            receipt?.TestedAt, receipt?.Device));
        return manifest;
    }

    private static async Task VerifyPayloadAsync(string root, PackManifest manifest, CancellationToken token)
    {
        var directory = Path.Combine(root, BackendFolder(manifest.Backend));
        EnsureOrdinaryEntry(directory, directory: true);
        var expectedNames = manifest.Files.Select(file => file.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expectedNames.SetEquals(Directory.EnumerateFileSystemEntries(directory).Select(path => Path.GetFileName(path)!)))
            throw new InvalidDataException("Installed runtime files do not match the manifest.");
        foreach (var file in manifest.Files)
        {
            var path = Path.Combine(directory, file.Name);
            EnsureOrdinaryEntry(path, directory: false);
            await using var input = OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
            if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 check failed for {file.Name}.");
        }
    }

    private static async Task CopyAndCheckAsync(string source, string target, string expected, CancellationToken token,
        Action<int> advance)
    {
        EnsureOrdinaryEntry(source, directory: false);
        await using var input = OpenRead(source);
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                sha256.AppendData(buffer, 0, count);
                advance(count);
            }
            if (!string.Equals(Convert.ToHexString(sha256.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 check failed for {Path.GetFileName(source)}.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    private RuntimePackInfo Describe(string id, PackManifest manifest, ActiveState state)
    {
        var root = PackDirectory(id);
        var receipt = ReadReceipt(root);
        var payload = Path.Combine(root, BackendFolder(manifest.Backend));
        var present = File.Exists(Path.Combine(payload, "llama-server.exe"));
        var selection = GetSelection(state, manifest.Backend);
        return new(id, manifest.Backend, manifest.Version, manifest.Origin, manifest.ReleaseNotes, FolderSize(payload),
            false, present, selection.Active == id, selection.Previous == id, present && receipt is not null,
            present && receipt?.TestedAt is not null, receipt?.Device);
    }

    private static long FolderSize(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.EnumerateFiles(path).Sum(file => new FileInfo(file).Length) : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static long PackageSize(string source, PackManifest manifest) => manifest.Files.Sum(file =>
    {
        var path = Path.Combine(source, file.Name);
        EnsureOrdinaryEntry(path, directory: false);
        return new FileInfo(path).Length;
    });

    private static VerificationReceipt? ReadReceipt(string root)
    {
        try { return ReadJson<VerificationReceipt>(Path.Combine(root, ReceiptName)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException) { return null; }
    }

    private ActiveState ReadState()
    {
        try { return ReadJson<ActiveState>(StateFile) ?? new(null, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException) { return new(null, null); }
    }

    private static Selection GetSelection(ActiveState state, ComputeBackend backend)
    {
        var saved = backend == ComputeBackend.Cpu ? state.Cpu : state.Vulkan;
        var prefix = BackendFolder(backend) + "-";
        bool IsValid(string? id) => id == Bundled || id is not null
            && id.StartsWith(prefix, StringComparison.Ordinal) && PackIdPattern().IsMatch(id);
        return new(IsValid(saved?.Active) ? saved!.Active : Bundled, IsValid(saved?.Previous) ? saved?.Previous : null);
    }

    private string PackDirectory(string id)
    {
        if (!PackIdPattern().IsMatch(id))
            throw new InvalidOperationException("Select an installed runtime pack.");
        return Path.Combine(storageRoot, id);
    }

    private PackManifest ReadInstalledManifest(string directory)
    {
        EnsureOrdinaryEntry(storageRoot, directory: true);
        EnsureOrdinaryEntry(directory, directory: true);
        var manifest = ValidateManifest(ReadJson<PackManifest>(Path.Combine(directory, ManifestName)));
        if (!string.Equals(Path.GetFileName(directory), ManifestId(manifest), StringComparison.Ordinal))
            throw new InvalidDataException("The installed runtime manifest has changed.");
        return manifest;
    }

    private static async Task<PackManifest> ReadManifestAsync(string path, CancellationToken token)
    {
        EnsureOrdinaryEntry(path, directory: false);
        await using var stream = OpenRead(path);
        if (stream.Length > 512 * 1024)
            throw new InvalidDataException("The runtime pack manifest is too large.");
        return ValidateManifest(await JsonSerializer.DeserializeAsync<PackManifest>(stream, Json, token).ConfigureAwait(false));
    }

    private static PackManifest ValidateManifest(PackManifest? manifest)
    {
        if (manifest is not { SchemaVersion: 1, Platform: "win-x64", Version.Length: > 0 and <= 80,
                Origin.Length: > 0 and <= 512, Files.Length: > 0 and <= 512 }
            || !Enum.IsDefined(manifest.Backend) || manifest.ReleaseNotes?.Length > 16000)
            throw new InvalidDataException("Use a schema 1 Windows x64 runtime manifest with a version, origin and file hashes.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is not { Name: not null, Sha256.Length: 64 }
                || !FileNamePattern().IsMatch(file.Name) || file.Name.EndsWith('.')
                || ReservedNamePattern().IsMatch(file.Name) || !file.Sha256.All(Uri.IsHexDigit) || !names.Add(file.Name))
                throw new InvalidDataException("Every runtime file needs a unique Windows file name and SHA-256 hash.");
        }
        if (!names.Contains("llama-server.exe"))
            throw new InvalidDataException("The manifest must include llama-server.exe.");
        return manifest with { ReleaseNotes = manifest.ReleaseNotes ?? "" };
    }

    private static void EnsureOrdinaryEntry(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new InvalidDataException("Use ordinary local files and folders for a runtime pack.");
    }

    private static string ManifestId(PackManifest manifest) => BackendFolder(manifest.Backend) + "-"
        + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest, Json))).ToLowerInvariant();

    private static string BackendFolder(ComputeBackend backend) => backend switch
    {
        ComputeBackend.Cpu => "cpu",
        ComputeBackend.Vulkan => "vulkan",
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    private static T? ReadJson<T>(string path)
    {
        if (!File.Exists(path))
            return default;
        EnsureOrdinaryEntry(path, directory: false);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 512 * 1024)
            throw new InvalidDataException("The runtime settings file is too large.");
        return JsonSerializer.Deserialize<T>(stream, Json);
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    [GeneratedRegex("^(cpu|vulkan)-[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PackIdPattern();
    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9._-]{0,119}$", RegexOptions.CultureInvariant)]
    private static partial Regex FileNamePattern();
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedNamePattern();

    private sealed record PackManifest(int SchemaVersion, string Version, ComputeBackend Backend, string Platform,
        string Origin, string ReleaseNotes, PackFile[] Files);
    private sealed record PackFile(string Name, string Sha256);
    private sealed record VerificationReceipt(DateTimeOffset VerifiedAt, DateTimeOffset? TestedAt, string? Device);
    private sealed record Selection(string Active, string? Previous);
    private sealed record ActiveState(Selection? Cpu, Selection? Vulkan);
}
