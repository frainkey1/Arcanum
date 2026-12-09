using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed record ProjectSource(Guid Id, Guid ProjectId, string Name, int Revision,
    Guid EditionId, string Extension, long ByteLength, DateTimeOffset ImportedAt, int PassageCount, bool Removed);

public sealed record ResearchEvidence(long PassageId, Guid SourceId, Guid EditionId,
    string SourceName, int Revision, string Locator, string Text, bool Superseded);

public sealed record ResearchCitation(int Number, ResearchEvidence Evidence, bool Cited);

public sealed record ProjectArtifact(Guid Id, Guid ProjectId, string Title, string Kind, Guid? ReplyId, DateTimeOffset UpdatedAt);

public sealed record ArtifactRevision(Guid ArtifactId, int Number, string Content, DateTimeOffset CreatedAt);

public sealed record AnalysisOrigin(Guid SourceId, Guid EditionId, string Recipe);

public sealed partial class ProjectResearchStore
{
    private readonly string connectionString;
    private readonly string snapshotsRoot;

    public ProjectResearchStore(SqliteConversationStore chatStore, string dataDirectory)
    {
        connectionString = chatStore.ResearchConnectionString;
        snapshotsRoot = Path.Combine(Path.GetFullPath(dataDirectory), "SourceSnapshots");
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var schema = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS research_sources (
                id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                name TEXT NOT NULL, current_revision INTEGER NOT NULL, removed INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS research_sources_project ON research_sources(project_id, removed, name);
            CREATE TABLE IF NOT EXISTS research_editions (
                id TEXT PRIMARY KEY, source_id TEXT NOT NULL REFERENCES research_sources(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL, extension TEXT NOT NULL, sha256 TEXT NOT NULL,
                byte_length INTEGER NOT NULL, imported_at TEXT NOT NULL, UNIQUE(source_id, revision)
            );
            CREATE TABLE IF NOT EXISTS research_passages (
                id INTEGER PRIMARY KEY AUTOINCREMENT, edition_id TEXT NOT NULL REFERENCES research_editions(id) ON DELETE CASCADE,
                locator TEXT NOT NULL, text TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS research_edition_passages ON research_passages(edition_id, id);
            CREATE VIRTUAL TABLE IF NOT EXISTS research_fts USING fts5(text, tokenize='unicode61 remove_diacritics 2');
            CREATE TRIGGER IF NOT EXISTS delete_research_fts AFTER DELETE ON research_passages
                BEGIN DELETE FROM research_fts WHERE rowid=old.id; END;
            CREATE TABLE IF NOT EXISTS research_citations (
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                reply_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE, number INTEGER NOT NULL,
                passage_id INTEGER NOT NULL REFERENCES research_passages(id) ON DELETE CASCADE,
                PRIMARY KEY(reply_id, number)
            );
            CREATE TABLE IF NOT EXISTS project_artifacts (
                id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                title TEXT NOT NULL, kind TEXT NOT NULL, reply_id TEXT REFERENCES messages(id) ON DELETE SET NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS artifacts_project ON project_artifacts(project_id, updated_at);
            CREATE INDEX IF NOT EXISTS artifacts_reply ON project_artifacts(reply_id);
            CREATE TABLE IF NOT EXISTS artifact_revisions (
                artifact_id TEXT NOT NULL REFERENCES project_artifacts(id) ON DELETE CASCADE,
                number INTEGER NOT NULL, content TEXT NOT NULL, created_at TEXT NOT NULL, PRIMARY KEY(artifact_id, number)
            );
            CREATE TABLE IF NOT EXISTS artifact_analysis_origins (
                artifact_id TEXT PRIMARY KEY REFERENCES project_artifacts(id) ON DELETE CASCADE,
                edition_id TEXT NOT NULL REFERENCES research_editions(id) ON DELETE CASCADE, recipe TEXT NOT NULL
            );
            """);
        schema.ExecuteNonQuery();
        transaction.Commit();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string Timestamp(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);
}
