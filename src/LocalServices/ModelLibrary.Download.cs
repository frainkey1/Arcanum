using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Arcanum.LocalServices;

public sealed partial class ModelLibrary
{
    public ModelCopy QueueDownload(HubFile file)
    {
        if (!file.IsValid || GgufNameHint(file.Path) != GgufKind.Unverified)
            throw new InvalidDataException("Select a valid standalone GGUF from Hugging Face.");
        lock (gate)
        {
            var existing = manifest.Transfers.FirstOrDefault(copy => copy.Remote == file &&
                copy.State is not (ModelCopyState.Cancelled or ModelCopyState.Completed));
            if (existing is not null)
                return existing;
            var id = Guid.NewGuid();
            Directory.CreateDirectory(manifest.ManagedFolder);
            var destination = Path.Combine(manifest.ManagedFolder, Path.GetFileName(file.Path));
            if (File.Exists(destination) || manifest.Transfers.Any(copy => Paths.Equals(copy.DestinationPath, destination)))
                destination = Path.Combine(manifest.ManagedFolder, $"{Path.GetFileNameWithoutExtension(file.Path)}-{id:N}.gguf");
            var transfer = new ModelCopy(id, destination, destination, file.Size, default, DateTime.UtcNow,
                ExpectedSha256: file.Sha256, Remote: file);
            Save(manifest with { Transfers = [.. manifest.Transfers, transfer],
                Excluded = manifest.Excluded.Where(path => !Paths.Equals(path, destination)).ToArray() });
            return transfer;
        }
    }

    public static async Task<bool> VerifyInstalledAsync(string path, string expectedSha256, CancellationToken token) =>
        File.Exists(path) && Matches(expectedSha256, await HashFileAsync(path, token).ConfigureAwait(false));

    private async Task<ModelCopy> DownloadAsync(ModelCopy current, HubFile file,
        IProgress<ModelCopyProgress>? progress, CancellationToken token)
    {
        var staging = StagingPath(current);
        try
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(current.DestinationPath))
            {
                if (current.Sha256 is null || !await VerifyInstalledAsync(current.DestinationPath, current.Sha256, token))
                    throw new IOException("The download destination is occupied.");
                return SaveCopy(current with { State = ModelCopyState.Completed, BytesCopied = file.Size, Error = null });
            }
            var length = PartLength(staging);
            if (length > file.Size)
            {
                File.Delete(staging);
                length = 0;
            }
            var free = new DriveInfo(Path.GetPathRoot(current.DestinationPath)!).AvailableFreeSpace;
            if (file.Size - length > free)
                throw new IOException("There is not enough free disk space for this download.");
            current = SaveCopy(current with { State = ModelCopyState.Copying, Error = null });
            if (length < file.Size)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, file.DownloadUri);
                if (length > 0)
                    request.Headers.Range = new RangeHeaderValue(length, null);
                using var response = await downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range?.From != length || range.To != file.Size - 1 || range.Length != file.Size)
                        throw new InvalidDataException("Hugging Face returned an unexpected download range.");
                }
                else
                    length = 0;
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await using var output = new FileStream(staging, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None,
                    1024 * 1024, useAsync: true);
                output.SetLength(length);
                output.Position = length;
                var buffer = new byte[1024 * 1024];
                var next = 0L;
                while (true)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    var count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    if (length + count > file.Size)
                        throw new InvalidDataException("The download exceeded the advertised file size.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    length += count;
                    if (Environment.TickCount64 >= next || length == file.Size)
                    {
                        progress?.Report(new(ModelCopyState.Copying, length, file.Size));
                        next = Environment.TickCount64 + 120;
                    }
                }
                output.Flush(flushToDisk: true);
            }
            if (length != file.Size)
                throw new IOException("The download ended early. Resume it from Transfers.");
            progress?.Report(new(ModelCopyState.Verifying, file.Size, file.Size));
            var hash = await HashFileAsync(staging, token).ConfigureAwait(false);
            var model = Inspect(staging, token, stagedDownload: true);
            if (file.Sha256 is { } expected && !Matches(expected, hash) ||
                model.State != LocalModelState.Available || model.Role != "Chat")
            {
                File.Delete(staging);
                throw new InvalidDataException("The download failed checksum or standalone chat GGUF validation.");
            }
            current = SaveCopy(current with { State = ModelCopyState.Verifying, Sha256 = hash, BytesCopied = file.Size });
            token.ThrowIfCancellationRequested();
            File.Move(staging, current.DestinationPath);
            return SaveCopy(current with { State = ModelCopyState.Completed, Error = null });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return SaveCopy(current with { State = ModelCopyState.Paused, BytesCopied = PartLength(staging), Error = null });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException
            or OperationCanceledException)
        {
            var message = error is OperationCanceledException ? "The download timed out. Resume it from Transfers." : error.Message;
            return SaveCopy(current with { State = ModelCopyState.Failed, BytesCopied = PartLength(staging), Error = message });
        }
    }
}
