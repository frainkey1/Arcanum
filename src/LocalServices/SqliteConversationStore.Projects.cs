using System.Globalization;
using Arcanum.Core;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed partial class SqliteConversationStore : IProjectStore
{
    private static void CreateProjectSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS projects (
                id TEXT NOT NULL PRIMARY KEY,
                name TEXT NOT NULL,
                instructions TEXT NOT NULL,
                summary TEXT NOT NULL,
                reviewed_memory TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS conversation_projects (
                conversation_id TEXT NOT NULL PRIMARY KEY REFERENCES conversations(id) ON DELETE CASCADE,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS conversation_project ON conversation_projects(project_id);
            """);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ChatProject> ListProjects()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT id, name, instructions, summary, reviewed_memory FROM projects
            ORDER BY name COLLATE NOCASE, rowid;
            """);
        using var reader = command.ExecuteReader();
        var projects = new List<ChatProject>();
        while (reader.Read())
            projects.Add(ReadProject(reader));
        return projects;
    }

    public ChatProject? GetProject(Guid projectId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT id, name, instructions, summary, reviewed_memory FROM projects WHERE id=$id;
            """, ("$id", projectId.ToString()));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadProject(reader) : null;
    }

    public ChatProject CreateProject(ProjectDetails details)
    {
        var project = NormalizeProject(Guid.NewGuid(), details);
        using var connection = Open();
        using var command = Command(connection, null, """
            INSERT INTO projects (id, name, instructions, summary, reviewed_memory)
            VALUES ($id, $name, $instructions, $summary, $memory);
            """, ("$id", project.Id.ToString()), ("$name", project.Name), ("$instructions", project.Instructions),
            ("$summary", project.Summary), ("$memory", project.ReviewedMemory));
        command.ExecuteNonQuery();
        return project;
    }

    public ChatProject UpdateProject(Guid projectId, ProjectDetails details)
    {
        var project = NormalizeProject(projectId, details);
        using var connection = Open();
        using var command = Command(connection, null, """
            UPDATE projects SET name=$name, instructions=$instructions, summary=$summary, reviewed_memory=$memory
            WHERE id=$id;
            """, ("$id", project.Id.ToString()), ("$name", project.Name), ("$instructions", project.Instructions),
            ("$summary", project.Summary), ("$memory", project.ReviewedMemory));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("This project is no longer available.");
        return project;
    }

    public void DeleteProject(Guid projectId)
    {
        using var connection = Open();
        using var command = Command(connection, null, "DELETE FROM projects WHERE id=$id;",
            ("$id", projectId.ToString()));
        command.ExecuteNonQuery();
    }

    public ChatProject? GetConversationProject(Guid conversationId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT p.id, p.name, p.instructions, p.summary, p.reviewed_memory
            FROM conversation_projects cp JOIN projects p ON p.id=cp.project_id
            WHERE cp.conversation_id=$chat;
            """, ("$chat", conversationId.ToString()));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadProject(reader) : null;
    }

    public void SetConversationProject(Guid conversationId, Guid? projectId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        SetProject(connection, transaction, conversationId, projectId);
        transaction.Commit();
    }

    public IReadOnlyList<Conversation> ListProjectConversations(Guid? projectId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT c.id, c.title, c.updated_at, c.workspace FROM conversations c
            LEFT JOIN conversation_projects cp ON cp.conversation_id=c.id
            WHERE cp.project_id IS $project
            ORDER BY c.updated_at DESC, c.rowid DESC;
            """, ("$project", projectId?.ToString() ?? (object)DBNull.Value));
        return ReadConversationRows(command);
    }

    private static void SetProject(SqliteConnection connection, SqliteTransaction transaction, Guid conversationId, Guid? projectId)
    {
        if (!projectId.HasValue)
        {
            using var detach = Command(connection, transaction,
                "DELETE FROM conversation_projects WHERE conversation_id=$chat;", ("$chat", conversationId.ToString()));
            detach.ExecuteNonQuery();
            return;
        }

        using var attach = Command(connection, transaction, """
            INSERT INTO conversation_projects (conversation_id, project_id)
            SELECT $chat, $project
            WHERE EXISTS (SELECT 1 FROM conversations WHERE id=$chat)
              AND EXISTS (SELECT 1 FROM projects WHERE id=$project)
            ON CONFLICT (conversation_id) DO UPDATE SET project_id=excluded.project_id;
            """, ("$chat", conversationId.ToString()), ("$project", projectId.Value.ToString()));
        if (attach.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The chat or project is no longer available.");
    }

    private static ChatProject NormalizeProject(Guid id, ProjectDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        ArgumentException.ThrowIfNullOrWhiteSpace(details.Name);
        return new(id, details.Name.Trim(), OptionalText(details.Instructions), OptionalText(details.Summary),
            OptionalText(details.ReviewedMemory));
    }

    private static string OptionalText(string? value) => string.IsNullOrWhiteSpace(value) ? "" : value;

    private static ChatProject ReadProject(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
}
