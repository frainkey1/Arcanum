using System.Security.Cryptography;
using System.Net.Http;
using System.Text.Json;

namespace Arcanum.LocalServices;

public enum ModelCopyState { Queued, CheckingSource, Copying, Verifying, Paused, Failed, Completed, Cancelled }

public sealed record ModelCopy(Guid Id, string SourcePath, string DestinationPath, long SizeBytes, DateTime SourceModifiedUtc,
    DateTime CreatedUtc, ModelCopyState State = ModelCopyState.Queued, long BytesCopied = 0, string? Sha256 = null,
    string? ExpectedSha256 = null, string? Error = null, HubFile? Remote = null);

public sealed record ModelCopyProgress(ModelCopyState State, long BytesCopied, long TotalBytes);

public sealed record ModelLibraryScan(IReadOnlyList<LocalModelFile> Models, IReadOnlyList<string> UnavailableRoots);

public sealed partial class ModelLibrary
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly object gate = new();
    private readonly string manifestPath;
    private readonly HttpClient downloadClient;
    private Manifest manifest;
    private Guid? activeCopy;

    public ModelLibrary(string dataDirectory, HttpClient? downloadClient = null)
    {
        this.downloadClient = downloadClient ?? HuggingFaceCatalog.Client;
        var data = Path.GetFullPath(dataDirectory);
        manifestPath = Path.Combine(data, "model-library.json");
        manifest = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath))
                ?? throw new InvalidDataException("The model library index is empty.")
            : new Manifest(Path.Combine(data, "models"), [], [], [], []);
        if (!FullPath(manifest.ManagedFolder) || manifest.Roots is null || manifest.Excluded is null ||
            manifest.Transfers is null || manifest.Catalog is null || manifest.Roots.Any(root => !FullPath(root)) ||
            manifest.Excluded.Any(path => !FullPath(path)) || manifest.Catalog.Any(entry => entry is null || !Valid(entry)) ||
            manifest.Transfers.Any(copy => copy is null || copy.Id == Guid.Empty || !FullPath(copy.SourcePath) ||
                !FullPath(copy.DestinationPath) || copy.SizeBytes <= 0 || copy.Remote is { IsValid: false }) ||
            manifest.OnlineCatalog?.Any(entry => entry is null || !Valid(entry) || entry.Remote?.IsValid != true) == true)
            throw new InvalidDataException("The model library index has invalid folders, transfers, or catalog entries.");
    }

    public string ManagedFolder
    {
        get { lock (gate) return manifest.ManagedFolder; }
    }

    public IReadOnlyList<string> Roots
    {
        get { lock (gate) return RootPaths(manifest); }
    }

    public IReadOnlyList<ModelCopy> Transfers
    {
        get
        {
            lock (gate)
                return manifest.Transfers.Select(PresentTransfer).OrderByDescending(copy => copy.CreatedUtc).ToArray();
        }
    }

    public void ChangeManagedFolder(string folder)
    {
        var path = Path.GetFullPath(folder);
        Directory.CreateDirectory(path);
        lock (gate)
            Save(manifest with { ManagedFolder = path, Roots = RootPaths(manifest).Where(root => !Paths.Equals(root, path)).ToArray() });
    }

    internal void MigrateDefaultFolder(string previous, string current)
    {
        if (File.Exists(manifestPath) && !Paths.Equals(manifest.ManagedFolder, previous))
            return;

        var roots = Directory.Exists(previous) ? manifest.Roots.Append(previous).Distinct(Paths).ToArray() : manifest.Roots;
        Save(manifest with { ManagedFolder = current, Roots = roots });
    }

    public void AddRoot(string folder)
    {
        var path = Path.GetFullPath(folder);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException("Choose an accessible model folder.");
        lock (gate)
        {
            if (!RootPaths(manifest).Contains(path, Paths))
                Save(manifest with { Roots = [.. manifest.Roots, path] });
        }
    }

    public void SetDiscoverable(string modelPath, bool discoverable)
    {
        var path = Path.GetFullPath(modelPath);
        lock (gate)
        {
            var excluded = manifest.Excluded.ToHashSet(Paths);
            if (discoverable ? excluded.Remove(path) : excluded.Add(path))
                Save(manifest with { Excluded = excluded.ToArray() });
        }
    }

    public ModelLibraryScan Scan(IEnumerable<string> registeredPaths, CancellationToken cancellationToken = default)
    {
        Manifest snapshot;
        lock (gate) snapshot = manifest;
        var files = registeredPaths.ToHashSet(Paths);
        var excluded = snapshot.Excluded.ToHashSet(Paths);
        var unavailable = new List<string>();
        foreach (var root in RootPaths(snapshot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A new library has no managed storage until its first copy or Open Folder action.
            if (Paths.Equals(root, snapshot.ManagedFolder) && !Directory.Exists(root))
                continue;
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    MatchCasing = MatchCasing.CaseInsensitive
                };
                foreach (var path in Directory.EnumerateFiles(root, "*.gguf", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!excluded.Contains(path))
                        files.Add(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unavailable.Add(root);
            }
        }
        var models = files.Select(path => Inspect(path, cancellationToken)).ToArray();
        return new ModelLibraryScan(models, unavailable);
    }

    public ModelCopy QueueCopy(string sourcePath, string? expectedSha256 = null)
    {
        var model = Inspect(sourcePath);
        if (model.State != LocalModelState.Available)
            throw new InvalidDataException(model.StatusDetail);
        lock (gate)
        {
            Directory.CreateDirectory(manifest.ManagedFolder);
            var destination = Path.Combine(manifest.ManagedFolder, Path.GetFileName(model.Path));
            if (Paths.Equals(model.Path, destination))
                throw new InvalidOperationException("This model is already in the managed folder. Link to it from Library.");
            var id = Guid.NewGuid();
            if (File.Exists(destination) || manifest.Transfers.Any(item => Paths.Equals(item.DestinationPath, destination)))
                destination = Path.Combine(manifest.ManagedFolder, $"{Path.GetFileNameWithoutExtension(model.Path)}-{id:N}.gguf");
            var copy = new ModelCopy(id, model.Path, destination, model.SizeBytes, model.ModifiedUtc, DateTime.UtcNow,
                ExpectedSha256: expectedSha256);
            var excluded = manifest.Excluded.Where(path => !Paths.Equals(path, destination)).ToArray();
            Save(manifest with { Transfers = [.. manifest.Transfers, copy], Excluded = excluded });
            return copy;
        }
    }

    public async Task<ModelCopy> RunCopyAsync(Guid id, IProgress<ModelCopyProgress>? progress, CancellationToken cancellationToken)
    {
        ModelCopy copy;
        lock (gate)
        {
            if (activeCopy is not null)
                throw new InvalidOperationException("A model transfer is already active.");
            copy = FindCopy(id);
            if (copy.State is ModelCopyState.Completed or ModelCopyState.Cancelled)
                throw new InvalidOperationException("Choose a transfer that can be resumed.");
            activeCopy = id;
        }

        try
        {
            return copy.Remote is { } remote
                ? await DownloadAsync(copy, remote, progress, cancellationToken).ConfigureAwait(false)
                : await CopyAsync(copy, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) activeCopy = null;
        }
    }

    private async Task<ModelCopy> CopyAsync(ModelCopy copy, IProgress<ModelCopyProgress>? progress, CancellationToken token)
    {
        const int bufferSize = 1024 * 1024;
        var stagingPath = StagingPath(copy);
        var current = copy;
        try
        {
            token.ThrowIfCancellationRequested();
            Report(ModelCopyState.CheckingSource, PartLength(stagingPath));
            if (File.Exists(current.DestinationPath))
            {
                if (current.Sha256 is null || File.Exists(stagingPath) ||
                    !Matches(current.Sha256, await HashFileAsync(current.DestinationPath, token).ConfigureAwait(false)))
                    throw new IOException("The destination is occupied. Cancel this transfer and create a new copy.");
                return SaveCopy(current with { State = ModelCopyState.Completed, BytesCopied = current.SizeBytes, Error = null });
            }

            await using var source = new FileStream(current.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (source.Length != current.SizeBytes || File.GetLastWriteTimeUtc(current.SourcePath) != current.SourceModifiedUtc)
                throw new IOException("The source changed. Cancel this transfer and select the current GGUF to start a fresh copy.");
            var checksum = Convert.ToHexString(await SHA256.HashDataAsync(source, token).ConfigureAwait(false));
            if (current.Sha256 is { } previous && !Matches(previous, checksum))
                throw new IOException("The source contents changed. Cancel this transfer and start a fresh copy.");
            if (current.ExpectedSha256 is { } expected && !Matches(expected, checksum))
                throw new InvalidDataException("The source SHA-256 does not match this catalog entry.");
            current = SaveCopy(current with { State = ModelCopyState.Copying, Sha256 = checksum, Error = null });

            await using (var destination = new FileStream(stagingPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var bytesCopied = destination.Length;
                if (bytesCopied > source.Length)
                    throw new InvalidDataException("The staged copy is invalid. Cancel and start a fresh copy.");
                // The final hash verifies the written prefix and suffix before publish, including on resume.
                source.Position = destination.Position = bytesCopied;
                Report(ModelCopyState.Copying, bytesCopied);
                var buffer = new byte[bufferSize];
                var nextReport = 0L;
                while (await source.ReadAsync(buffer, token).ConfigureAwait(false) is var count && count > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    bytesCopied += count;
                    if (Environment.TickCount64 >= nextReport || bytesCopied == source.Length)
                    {
                        Report(ModelCopyState.Copying, bytesCopied);
                        nextReport = Environment.TickCount64 + 100;
                    }
                }
                destination.Flush(flushToDisk: true);
            }
            current = SaveCopy(current with { State = ModelCopyState.Verifying, BytesCopied = current.SizeBytes });
            Report(ModelCopyState.Verifying, current.SizeBytes);
            if (!Matches(checksum, await HashFileAsync(stagingPath, token).ConfigureAwait(false)))
            {
                File.Delete(stagingPath);
                throw new InvalidDataException("The staged copy failed verification. Retry to copy the file again.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(stagingPath, current.DestinationPath);
            return SaveCopy(current with { State = ModelCopyState.Completed, Error = null });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return SaveCopy(current with { State = ModelCopyState.Paused, BytesCopied = PartLength(stagingPath), Error = null });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return SaveCopy(current with { State = ModelCopyState.Failed, BytesCopied = PartLength(stagingPath), Error = error.Message });
        }

        void Report(ModelCopyState state, long done) => progress?.Report(new ModelCopyProgress(state, done, current.SizeBytes));
    }

    public void CancelCopy(Guid id)
    {
        lock (gate)
        {
            if (activeCopy == id)
                throw new InvalidOperationException("Pause the model transfer before cancelling it.");
            var copy = FindCopy(id);
            if (copy.State == ModelCopyState.Completed)
                return;
            File.Delete(StagingPath(copy));
            SaveCopy(copy with { State = ModelCopyState.Cancelled, BytesCopied = 0, Error = null });
        }
    }

    public void ClearFinished()
    {
        lock (gate)
            Save(manifest with { Transfers = manifest.Transfers.Where(copy =>
                copy.State is not (ModelCopyState.Completed or ModelCopyState.Cancelled)).ToArray() });
    }

    private static string[] RootPaths(Manifest snapshot) =>
        new[] { snapshot.ManagedFolder }.Concat(snapshot.Roots).Distinct(Paths).ToArray();

    private ModelCopy FindCopy(Guid id) => manifest.Transfers.FirstOrDefault(transfer => transfer.Id == id)
        ?? throw new InvalidOperationException("The model transfer could not be found.");

    private static string StagingPath(ModelCopy copy) =>
        Path.Combine(Path.GetDirectoryName(copy.DestinationPath)!, $".localchat-{copy.Id:N}.partial");

    private static long PartLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    private ModelCopy PresentTransfer(ModelCopy copy) => copy.Id != activeCopy &&
        copy.State is ModelCopyState.Copying or ModelCopyState.CheckingSource or ModelCopyState.Verifying
        ? copy with { State = ModelCopyState.Paused, BytesCopied = PartLength(StagingPath(copy)) } : copy;

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
    }

    private static bool Matches(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static bool FullPath(string? path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);

    private ModelCopy SaveCopy(ModelCopy copy)
    {
        lock (gate)
        {
            Save(manifest with { Transfers = manifest.Transfers.Select(item => item.Id == copy.Id ? copy : item).ToArray() });
            return copy;
        }
    }

    private void Save(Manifest updated)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        var temporary = manifestPath + ".partial";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, updated, new JsonSerializerOptions { WriteIndented = true });
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, manifestPath, overwrite: true);
        manifest = updated;
    }

    private sealed record Manifest(string ManagedFolder, string[] Roots, string[] Excluded, ModelCopy[] Transfers,
        ModelCatalogEntry[] Catalog, ModelCatalogEntry[]? OnlineCatalog = null, string[]? RefreshedStarterRepositories = null);
}
