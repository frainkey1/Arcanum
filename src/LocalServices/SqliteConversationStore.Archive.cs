using System.Globalization;
using Arcanum.Core;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed partial class SqliteConversationStore
{
    private static void EnsureArchiveSchema(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS conversation_archive (
                conversation_id TEXT PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                archived_at TEXT NOT NULL
            );
            """);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<Conversation> ListArchived()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT c.id, c.title, c.updated_at, c.workspace FROM conversations c
            JOIN conversation_archive a ON a.conversation_id=c.id
            ORDER BY a.archived_at DESC, c.rowid DESC;
            """);
        return ReadConversationRows(command);
    }

    public IReadOnlyList<Conversation> ListActiveConversations(ChatWorkspace? workspace, Guid? projectId = null)
    {
        using var connection = Open();
        var source = projectId.HasValue
            ? "conversation_projects p CROSS JOIN conversations c ON c.id=p.conversation_id AND p.project_id=$project"
            : "conversations c";
        var scope = workspace.HasValue ? "c.workspace=$workspace AND " : "";
        using var command = Command(connection, null, $"""
            SELECT c.id, c.title, c.updated_at, c.workspace FROM {source}
            WHERE {scope}NOT EXISTS (SELECT 1 FROM conversation_archive a WHERE a.conversation_id=c.id)
            ORDER BY c.updated_at DESC, c.rowid DESC;
            """);
        if (workspace is { } value)
            command.Parameters.AddWithValue("$workspace", (int)value);
        if (projectId is { } project)
            command.Parameters.AddWithValue("$project", project.ToString());
        return ReadConversationRows(command);
    }

    public IReadOnlyList<Conversation> ListArchiveCandidates(DateTimeOffset cutoff, Guid? activeConversation)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT c.id, c.title, c.updated_at, c.workspace FROM conversations c
            WHERE c.updated_at < $cutoff AND c.id <> $active AND trim(c.draft)=''
                AND c.head_id IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM conversation_archive a WHERE a.conversation_id=c.id)
                AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.conversation_id=c.id AND m.role=1 AND m.status=0)
            ORDER BY c.updated_at;
            """, ("$cutoff", Timestamp(cutoff)), ("$active", activeConversation?.ToString() ?? ""));
        return ReadConversationRows(command);
    }

    public void SetArchived(Guid id, bool archived)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = archived ? Command(connection, transaction, """
            INSERT OR IGNORE INTO conversation_archive (conversation_id, archived_at)
            SELECT id, $now FROM conversations WHERE id=$id
              AND NOT EXISTS (SELECT 1 FROM messages WHERE conversation_id=$id AND role=1 AND status=0);
            """, ("$id", id.ToString()), ("$now", Timestamp(DateTimeOffset.UtcNow))) :
            Command(connection, transaction, """
                DELETE FROM conversation_archive WHERE conversation_id=$id;
                UPDATE conversations SET updated_at=$now WHERE id=$id AND changes()=1;
                """, ("$id", id.ToString()), ("$now", Timestamp(DateTimeOffset.UtcNow)));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static List<Conversation> ReadConversationRows(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var conversations = new List<Conversation>();
        while (reader.Read())
            conversations.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture), (ChatWorkspace)reader.GetInt32(3)));
        return conversations;
    }
}
