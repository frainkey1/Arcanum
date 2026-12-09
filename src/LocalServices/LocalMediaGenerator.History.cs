using System.IO;
using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed partial class LocalMediaGenerator
{
    private const string ResultMetadataFile = "result.json";
    private string ResultsDirectory => Path.GetFullPath(Path.Combine(dataDirectory, "media-results"));

    public IReadOnlyList<MediaGenerationResult> ReadHistory()
    {
        var directory = ResultsDirectory;
        if (!Directory.Exists(directory) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            return [];

        var results = new List<MediaGenerationResult>();
        foreach (var jobDirectory in Directory.EnumerateDirectories(directory))
        {
            if (!Guid.TryParseExact(Path.GetFileName(jobDirectory), "N", out _))
                continue;
            try
            {
                if (File.GetAttributes(jobDirectory).HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (ReadSavedResult(jobDirectory) is { } result)
                    results.Add(result);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Other jobs remain available if a particular output was removed or is inaccessible.
            }
        }
        return results.OrderByDescending(result => result.CompletedAt).ToArray();
    }

    public void CopySavedResult(MediaGenerationResult result, MediaGenerationScope scope)
    {
        var job = Path.Combine(ResultsDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        var target = Path.Combine(job, Path.GetFileName(result.Path));
        var metadata = Path.Combine(job, ResultMetadataFile);
        try
        {
            File.Copy(result.Path, target);
            File.WriteAllText(metadata, JsonSerializer.Serialize(new SavedResult(result.Mode, result.CompletedAt, scope)));
        }
        catch
        {
            DeleteIncomplete(metadata);
            DeleteIncomplete(target);
            Directory.Delete(job);
            throw;
        }
    }

    private static MediaGenerationResult? ReadSavedResult(string directory)
    {
        var metadataPath = Path.Combine(directory, ResultMetadataFile);
        var metadataFile = new FileInfo(metadataPath);
        if (metadataFile.Exists && !metadataFile.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            metadataFile.Length <= 16 * 1024)
        {
            try
            {
                var saved = JsonSerializer.Deserialize<SavedResult>(File.ReadAllText(metadataPath));
                if (saved is not null && saved.CompletedAt != default && Enum.IsDefined(saved.Mode))
                    return ReadOutput(directory, saved.Mode, saved.Scope, saved.CompletedAt);
            }
            catch (JsonException) { }
        }

        // Earlier releases retained the media without writing a record.
        return ReadOutput(directory, MediaGenerationMode.TextToImage)
            ?? ReadOutput(directory, MediaGenerationMode.TextToVideo);
    }

    private static MediaGenerationResult? ReadOutput(string directory, MediaGenerationMode mode,
        MediaGenerationScope scope = default, DateTimeOffset completedAt = default)
    {
        var video = mode == MediaGenerationMode.TextToVideo;
        var path = Path.Combine(directory, video ? "result.mp4" : "result.png");
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return null;
        try { RequireOutput(path, video ? "MP4" : "PNG"); }
        catch (InvalidOperationException) { return null; }
        return new MediaGenerationResult(path, mode, scope, completedAt == default ? file.LastWriteTimeUtc : completedAt);
    }

    private static async Task WriteResultMetadataAsync(string directory, MediaGenerationResult result, CancellationToken token)
    {
        var metadataPath = Path.Combine(directory, ResultMetadataFile);
        var pending = metadataPath + ".tmp";
        try
        {
            var metadata = new SavedResult(result.Mode, result.CompletedAt, result.Scope);
            await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(metadata), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(pending, metadataPath);
        }
        finally
        {
            DeleteIncomplete(pending);
        }
    }

    private sealed record SavedResult(MediaGenerationMode Mode, DateTimeOffset CompletedAt, MediaGenerationScope Scope);
}
