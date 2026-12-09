using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed partial class ProjectResearchStore
{
    public const long MaximumSourceBytes = 50 * 1024 * 1024;
    private const int MaximumIndexedCharacters = 1_500_000;
    private const int MaximumPassageLength = 1200;
    private static readonly string[] SourceExtensions =
        [".txt", ".md", ".markdown", ".htm", ".html", ".pdf", ".docx", ".xlsx", ".pptx",
         ".csv", ".json", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"];
    private static readonly Regex QueryWords = new(@"\p{L}[\p{L}\p{M}\p{N}]*|\p{N}+", RegexOptions.NonBacktracking);
    private static readonly HashSet<string> CommonQueryWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "does", "for", "from", "how", "in", "is", "it",
        "of", "on", "or", "the", "to", "was", "were", "what", "when", "where", "which", "who", "with", "would"
    };
    private const string SourceFields = """
        SELECT s.id, s.project_id, s.name, e.revision, e.id, e.extension, e.byte_length, e.imported_at,
            (SELECT COUNT(*) FROM research_passages p WHERE p.edition_id=e.id), s.removed
        FROM research_sources s JOIN research_editions e ON e.source_id=s.id
        """;
    private const string EvidenceFields = """
        p.id, s.id, e.id, s.name, e.revision, p.locator, p.text, (s.removed=1 OR e.revision<>s.current_revision)
        """;

    public IReadOnlyList<ProjectSource> ListSources(Guid projectId)
    {
        using var connection = Open();
        using var command = Command(connection, null, SourceFields + """
             WHERE s.project_id=$project AND s.removed=0 AND e.revision=s.current_revision
             ORDER BY s.name COLLATE NOCASE, s.id;
            """, ("$project", projectId.ToString()));
        using var reader = command.ExecuteReader();
        var sources = new List<ProjectSource>();
        while (reader.Read())
            sources.Add(ReadSource(reader));
        return sources;
    }

    public IReadOnlyList<ProjectSource> ListSourceRevisions(Guid projectId, Guid sourceId)
    {
        using var connection = Open();
        using var command = Command(connection, null, SourceFields + """
             WHERE s.project_id=$project AND s.id=$source ORDER BY e.revision DESC;
            """, ("$project", projectId.ToString()), ("$source", sourceId.ToString()));
        using var reader = command.ExecuteReader();
        var sources = new List<ProjectSource>();
        while (reader.Read())
            sources.Add(ReadSource(reader));
        return sources;
    }

    public async Task<ProjectSource> ImportSourceAsync(Guid projectId, string path, CancellationToken token,
        ProjectSource? replace = null)
    {
        var fullPath = Path.GetFullPath(path);
        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (!SourceExtensions.Contains(extension))
            throw new InvalidDataException("This file type is unavailable in Project Sources.");
        if (IsRemoteSource(fullPath) || fullPath.StartsWith(snapshotsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose an original file from a local drive.");
        if (replace is { } prior && (prior.ProjectId != projectId || prior.Removed))
            throw new InvalidOperationException("The source is no longer active in this project.");

        Directory.CreateDirectory(snapshotsRoot);
        var editionId = Guid.NewGuid();
        var stagingPath = SnapshotFile(editionId, ".import" + extension);
        var destination = SnapshotFile(editionId, extension);
        var moved = false;
        var committed = false;
        try
        {
            var (length, hash) = await CopySnapshotAsync(fullPath, stagingPath, token).ConfigureAwait(false);
            if (replace is { } current && IsSameEdition(projectId, current, hash))
                return current;

            var content = await DocumentExtraction.ExtractAsync(stagingPath, token).ConfigureAwait(false);
            var chunks = SplitPassages(content, token);
            if (chunks.Count == 0)
                throw new InvalidDataException("No readable text was found in this file.");
            token.ThrowIfCancellationRequested();
            var source = new ProjectSource(replace?.Id ?? Guid.NewGuid(), projectId, replace?.Name ?? Path.GetFileName(fullPath),
                (replace?.Revision ?? 0) + 1, editionId, extension, length, DateTimeOffset.UtcNow, chunks.Count, false);
            File.Move(stagingPath, destination);
            moved = true;
            StoreEdition(source, hash, chunks, token);
            committed = true;
            return source;
        }
        finally
        {
            TryDeleteSnapshot(stagingPath);
            if (moved && !committed)
                TryDeleteSnapshot(destination);
        }
    }

    private static async Task<(long Length, string Hash)> CopySnapshotAsync(string source, string target, CancellationToken token)
    {
        for (FileSystemInfo? entry = new FileInfo(source); entry is not null;
             entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
        {
            if (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                entry.ResolveLinkTarget(returnFinalTarget: true) is { } targetEntry && IsRemoteSource(targetEntry.FullName))
                throw new InvalidDataException("Choose a local copy of this source.");
        }
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        if (input.Length > MaximumSourceBytes)
            throw new InvalidDataException("Select a file no larger than 50 MB.");
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaximumSourceBytes)
                throw new InvalidDataException("The source grew beyond the 50 MB limit during import.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return (total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static bool IsRemoteSource(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ||
        Path.GetPathRoot(path) is { Length: > 0 } volume && new DriveInfo(volume).DriveType == DriveType.Network;

    private static List<ExtractedPassage> SplitPassages(IEnumerable<ExtractedPassage> content, CancellationToken token)
    {
        var result = new List<ExtractedPassage>();
        var total = 0;
        foreach (var passage in content)
        {
            token.ThrowIfCancellationRequested();
            var text = passage.Text.ReplaceLineEndings("\n").Replace("\0", "").Trim();
            if (text.Length == 0)
                continue;
            total = checked(total + text.Length);
            if (total > MaximumIndexedCharacters || result.Count >= 10_000)
                throw new InvalidDataException("This source contains too much extracted text. Import a smaller section.");
            var locator = passage.Locator.Length > 240 ? passage.Locator[..240] : passage.Locator;
            var start = 0;
            var part = 1;
            while (start < text.Length)
            {
                var length = Math.Min(MaximumPassageLength, text.Length - start);
                if (start + length < text.Length)
                {
                    var split = text.AsSpan(start, length).LastIndexOfAny(' ', '\n', '\t');
                    if (split >= length / 2)
                        length = split + 1;
                    else if (char.IsHighSurrogate(text[start + length - 1]))
                        length--;
                }
                var section = text.AsSpan(start, length).Trim();
                if (!section.IsEmpty)
                    result.Add(new(text.Length <= MaximumPassageLength ? locator : $"{locator} · part {part++}", section.ToString()));
                start += length;
            }
        }
        return result;
    }

    private bool IsSameEdition(Guid projectId, ProjectSource source, string hash)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT 1 FROM research_sources s JOIN research_editions e ON e.source_id=s.id
            WHERE s.project_id=$project AND s.id=$source AND s.removed=0 AND s.current_revision=e.revision AND e.id=$edition
              AND e.sha256=$hash;
            """, ("$project", projectId.ToString()), ("$source", source.Id.ToString()),
            ("$edition", source.EditionId.ToString()), ("$hash", hash));
        return command.ExecuteScalar() is not null;
    }

    private void StoreEdition(ProjectSource source, string hash, IReadOnlyList<ExtractedPassage> chunks, CancellationToken token)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var sourceId = source.Id.ToString();
        using var update = source.Revision == 1
            ? Command(connection, transaction, """
                INSERT INTO research_sources(id, project_id, name, current_revision) VALUES($source, $project, $name, 1);
                """, ("$source", sourceId), ("$project", source.ProjectId.ToString()), ("$name", source.Name))
            : Command(connection, transaction, """
                UPDATE research_sources SET current_revision=$revision
                WHERE id=$source AND project_id=$project AND removed=0 AND current_revision=$revision-1;
                """, ("$source", sourceId), ("$project", source.ProjectId.ToString()), ("$revision", source.Revision));
        if (update.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The source changed while this file was being indexed. Refresh and try again.");
        if (source.Revision > 1)
            DeleteActiveIndex(connection, transaction, source.Id, source.Revision - 1);

        var editionId = source.EditionId.ToString();
        using (var edition = Command(connection, transaction, """
            INSERT INTO research_editions(id, source_id, revision, extension, sha256, byte_length, imported_at)
            VALUES($edition, $source, $revision, $extension, $hash, $length, $time);
            """, ("$edition", editionId), ("$source", sourceId), ("$revision", source.Revision), ("$extension", source.Extension),
            ("$hash", hash), ("$length", source.ByteLength), ("$time", Timestamp(source.ImportedAt))))
            edition.ExecuteNonQuery();

        using var passage = Command(connection, transaction, """
            INSERT INTO research_passages(edition_id, locator, text) VALUES($edition, $locator, $text) RETURNING id;
            """, ("$edition", editionId), ("$locator", ""), ("$text", ""));
        using var index = Command(connection, transaction, "INSERT INTO research_fts(rowid, text) VALUES($row, $text);",
            ("$row", 0L), ("$text", ""));
        foreach (var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            passage.Parameters["$locator"].Value = chunk.Locator;
            passage.Parameters["$text"].Value = chunk.Text;
            index.Parameters["$row"].Value = (long)passage.ExecuteScalar()!;
            index.Parameters["$text"].Value = $"{source.Name} {chunk.Locator}\n{chunk.Text}";
            index.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public void RemoveSource(Guid projectId, ProjectSource source)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var remove = Command(connection, transaction, """
            UPDATE research_sources SET removed=1 WHERE id=$source AND project_id=$project AND removed=0 AND current_revision=$revision;
            """, ("$source", source.Id.ToString()), ("$project", projectId.ToString()), ("$revision", source.Revision));
        if (remove.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("This source changed. Refresh the list and try again.");
        DeleteActiveIndex(connection, transaction, source.Id, source.Revision);
        transaction.Commit();
    }

    private static void DeleteActiveIndex(SqliteConnection connection, SqliteTransaction transaction, Guid sourceId, int revision)
    {
        using var remove = Command(connection, transaction, """
            DELETE FROM research_fts WHERE rowid IN (
                SELECT p.id FROM research_passages p JOIN research_editions e ON e.id=p.edition_id
                WHERE e.source_id=$source AND e.revision=$revision);
            """, ("$source", sourceId.ToString()), ("$revision", revision));
        remove.ExecuteNonQuery();
    }

    public IReadOnlyList<string> ListProjectSnapshotFiles(Guid projectId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT e.id, e.extension FROM research_editions e JOIN research_sources s ON s.id=e.source_id
            WHERE s.project_id=$project;
            """, ("$project", projectId.ToString()));
        using var reader = command.ExecuteReader();
        var files = new List<string>();
        while (reader.Read())
        {
            var extension = reader.GetString(1);
            if (!SourceExtensions.Contains(extension) || !Guid.TryParse(reader.GetString(0), out var edition))
                continue;
            var path = SnapshotFile(edition, extension);
            if (File.Exists(path))
                files.Add(path);
        }
        return files;
    }

    public string GetSnapshotPath(Guid projectId, Guid editionId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT e.extension FROM research_editions e JOIN research_sources s ON s.id=e.source_id
            WHERE s.project_id=$project AND e.id=$edition;
            """, ("$project", projectId.ToString()), ("$edition", editionId.ToString()));
        if (command.ExecuteScalar() is not string extension || !SourceExtensions.Contains(extension))
            throw new InvalidOperationException("The source revision is no longer available.");
        var path = SnapshotFile(editionId, extension);
        if (!File.Exists(path))
            throw new FileNotFoundException("The stored source file could not be found.");
        return path;
    }

    public IReadOnlyList<ResearchEvidence> ReadPassages(Guid projectId, Guid editionId, int limit = 250)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT " + EvidenceFields + """
             FROM research_passages p JOIN research_editions e ON e.id=p.edition_id JOIN research_sources s ON s.id=e.source_id
            WHERE s.project_id=$project AND e.id=$edition ORDER BY p.id LIMIT $limit;
            """, ("$project", projectId.ToString()), ("$edition", editionId.ToString()), ("$limit", Math.Clamp(limit, 1, 1000)));
        using var reader = command.ExecuteReader();
        var evidence = new List<ResearchEvidence>();
        while (reader.Read())
            evidence.Add(ReadEvidence(reader));
        return evidence;
    }

    public IReadOnlyList<ResearchEvidence> SearchSources(Guid projectId, string query,
        IReadOnlyCollection<Guid>? sourceIds = null, int limit = 25)
    {
        var words = QueryWords.Matches(query[..Math.Min(query.Length, 2048)])
            .Select(match => match.Value).Where(word => word.Length <= 80).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        var primary = words.Where(word => !CommonQueryWords.Contains(word)).ToArray();
        if (words.Length == 0 || sourceIds?.Count == 0)
            return [];
        var searchWords = (primary.Length > 0 ? primary : words).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expression = string.Join(" OR ", searchWords.Select(word => "\"" + word + "\""));
        using var connection = Open();
        connection.CreateFunction("local_relevance", (string text, string name, string locator) =>
            3 * MatchedTerms(text, searchWords) + MatchedTerms(name + " " + locator, searchWords), isDeterministic: true);
        using var command = Command(connection, null, "SELECT " + EvidenceFields + """
             FROM research_fts JOIN research_passages p ON p.id=research_fts.rowid
            JOIN research_editions e ON e.id=p.edition_id JOIN research_sources s ON s.id=e.source_id
            WHERE research_fts MATCH $query AND s.project_id=$project AND s.removed=0 AND e.revision=s.current_revision
              AND ($scope IS NULL OR s.id IN (SELECT value FROM json_each($scope)))
            ORDER BY local_relevance(p.text, s.name, p.locator) DESC, p.id LIMIT $limit;
            """, ("$query", expression), ("$project", projectId.ToString()), ("$limit", Math.Clamp(limit, 1, 100)),
            ("$scope", sourceIds is null ? null : JsonSerializer.Serialize(sourceIds)));
        using var reader = command.ExecuteReader();
        var evidence = new List<ResearchEvidence>();
        while (reader.Read())
            evidence.Add(ReadEvidence(reader));
        return evidence;
    }

    private static int MatchedTerms(string text, IReadOnlySet<string> words) => QueryWords.Matches(text)
        .Select(match => match.Value).Where(words.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    private string SnapshotFile(Guid id, string extension) => Path.Combine(snapshotsRoot, id.ToString("N") + extension);

    private static void TryDeleteSnapshot(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static ProjectSource ReadSource(SqliteDataReader row) => new(
        Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2), row.GetInt32(3),
        Guid.Parse(row.GetString(4)), row.GetString(5), row.GetInt64(6), ParseTime(row.GetString(7)), row.GetInt32(8), row.GetBoolean(9));

    private static ResearchEvidence ReadEvidence(SqliteDataReader row, int offset = 0) => new(
        row.GetInt64(offset), Guid.Parse(row.GetString(offset + 1)), Guid.Parse(row.GetString(offset + 2)), row.GetString(offset + 3),
        row.GetInt32(offset + 4), row.GetString(offset + 5), row.GetString(offset + 6), row.GetBoolean(offset + 7));
}
