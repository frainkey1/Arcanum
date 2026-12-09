using System.Globalization;
using Arcanum.Core;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed partial class SqliteConversationStore
{
    private static void UpgradeHistory(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var migrate = Command(connection, transaction, """
            ALTER TABLE conversations ADD COLUMN head_id TEXT;
            ALTER TABLE conversations ADD COLUMN draft TEXT NOT NULL DEFAULT '';
            ALTER TABLE messages ADD COLUMN parent_id TEXT REFERENCES messages(id);
            WITH parents AS MATERIALIZED (
                SELECT id, lag(id) OVER (PARTITION BY conversation_id ORDER BY position) AS parent FROM messages
            )
            UPDATE messages SET parent_id=(SELECT parent FROM parents WHERE parents.id=messages.id);
            UPDATE conversations SET head_id=(SELECT id FROM messages WHERE conversation_id=conversations.id
                ORDER BY position DESC LIMIT 1);
            CREATE INDEX message_children ON messages(parent_id);
            CREATE TABLE workspace_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE VIRTUAL TABLE message_search USING fts5(text, content='messages', content_rowid='position', tokenize='trigram');
            INSERT INTO message_search(message_search) VALUES ('rebuild');
            CREATE TRIGGER message_search_insert AFTER INSERT ON messages BEGIN
                INSERT INTO message_search(rowid,text) VALUES (new.position,new.text);
            END;
            CREATE TRIGGER message_search_delete AFTER DELETE ON messages BEGIN
                INSERT INTO message_search(message_search,rowid,text) VALUES ('delete',old.position,old.text);
            END;
            CREATE TRIGGER message_search_update AFTER UPDATE OF text ON messages WHEN new.text <> old.text BEGIN
                INSERT INTO message_search(message_search,rowid,text) VALUES ('delete',old.position,old.text);
                INSERT INTO message_search(rowid,text) VALUES (new.position,new.text);
            END;
            PRAGMA user_version=2;
            """);
        migrate.ExecuteNonQuery();
    }

    private static void EnsureConversationWorkspace(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var check = Command(connection, transaction,
            "SELECT 1 FROM pragma_table_info('conversations') WHERE name='workspace';");
        if (check.ExecuteScalar() is null)
        {
            using var migrate = Command(connection, transaction,
                "ALTER TABLE conversations ADD COLUMN workspace INTEGER NOT NULL DEFAULT 0;");
            migrate.ExecuteNonQuery();
        }

        using var index = Command(connection, transaction,
            "CREATE INDEX IF NOT EXISTS conversation_workspace_recent ON conversations(workspace, updated_at);");
        index.ExecuteNonQuery();
    }

    private static ChatWorkspace ReadWorkspace(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = Command(connection, transaction, "SELECT workspace FROM conversations WHERE id=$id;", ("$id", DbId(id)));
        return (ChatWorkspace)Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public string ReadDraft(Guid? conversationId, Guid? draftProjectId = null, ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        using var connection = Open();
        using var command = Command(connection, null, conversationId.HasValue
            ? "SELECT draft FROM conversations WHERE id=$chat;"
            : "SELECT value FROM workspace_state WHERE key=$key;", ("$chat", DbId(conversationId)), ("$key", DraftKey(draftProjectId, workspace)));
        return command.ExecuteScalar() as string ?? "";
    }

    public void SaveDraft(Guid? conversationId, string draft, Guid? draftProjectId = null, ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        using var connection = Open();
        using var command = Command(connection, null, conversationId.HasValue
            ? "UPDATE conversations SET draft=$draft WHERE id=$chat;"
            : "INSERT INTO workspace_state(key,value) VALUES ($key,$draft) ON CONFLICT(key) DO UPDATE SET value=excluded.value;",
            ("$chat", DbId(conversationId)), ("$draft", draft), ("$key", DraftKey(draftProjectId, workspace)));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ConversationBranch> ListBranches(Guid conversationId)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT m.id, CASE WHEN trim(m.text)='' THEN COALESCE(p.text,'') ELSE m.text END, m.id=c.head_id
            FROM messages m JOIN conversations c ON c.id=m.conversation_id
            LEFT JOIN messages p ON p.id=m.parent_id
            WHERE c.id=$chat AND (m.id=c.head_id OR NOT EXISTS (SELECT 1 FROM messages child WHERE child.parent_id=m.id))
            ORDER BY m.position;
            """, ("$chat", DbId(conversationId)));
        using var reader = command.ExecuteReader();
        var branches = new List<ConversationBranch>();
        while (reader.Read())
            branches.Add(new(Guid.Parse(reader.GetString(0)), Preview(reader.GetString(1)), reader.GetBoolean(2)));
        return branches;
    }

    public ChatMessage BeginBranch(Guid conversationId, Guid messageId, string? editedPrompt, string model)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var path = ReadPath(connection, transaction, conversationId, messageId);
        var message = path.LastOrDefault() ?? throw new InvalidOperationException("This message is no longer available.");
        Guid parent;
        if (editedPrompt is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(editedPrompt);
            if (message.Role != ChatRole.User)
                throw new InvalidOperationException("Only a user message can be edited.");
            var revision = message with { Id = Guid.NewGuid(), Text = editedPrompt };
            Insert(connection, transaction, revision);
            parent = revision.Id;
        }
        else
        {
            if (message.Role != ChatRole.Assistant || message.Status == ReplyStatus.Pending ||
                path.LastOrDefault(item => item.Role == ChatRole.User) is not { } user)
                throw new InvalidOperationException("This reply cannot be regenerated.");
            parent = user.Id;
        }
        var reply = NewReply(conversationId, model) with { ParentId = parent };
        Insert(connection, transaction, reply);
        SetHead(connection, transaction, conversationId, reply.Id);
        Touch(connection, transaction, conversationId);
        transaction.Commit();
        return reply;
    }

    public (Conversation Chat, IReadOnlyDictionary<Guid, Guid> MessageIds) ForkConversation(Guid conversationId, Guid messageId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var path = ReadPath(connection, transaction, conversationId, messageId);
        if (path.LastOrDefault() is not { Role: ChatRole.Assistant, Status: ReplyStatus.Completed })
            throw new InvalidOperationException("Choose a completed reply to branch from.");

        using var source = Command(connection, transaction, "SELECT title FROM conversations WHERE id=$chat;",
            ("$chat", DbId(conversationId)));
        var chat = new Conversation(Guid.NewGuid(), "Branch of " + (string)source.ExecuteScalar()!, DateTimeOffset.UtcNow,
            ReadWorkspace(connection, transaction, conversationId));
        using var create = Command(connection, transaction,
            "INSERT INTO conversations(id,title,updated_at,workspace) VALUES ($id,$title,$updated,$workspace);",
            ("$id", DbId(chat.Id)), ("$title", chat.Title), ("$updated", Timestamp(chat.UpdatedAt)), ("$workspace", (int)chat.Workspace));
        create.ExecuteNonQuery();
        using var project = Command(connection, transaction, """
            INSERT INTO conversation_projects(conversation_id,project_id)
                SELECT $target,project_id FROM conversation_projects WHERE conversation_id=$source;
            """, ("$target", DbId(chat.Id)), ("$source", DbId(conversationId)));
        project.ExecuteNonQuery();

        var ids = new Dictionary<Guid, Guid>();
        Guid? parent = null;
        foreach (var message in path)
        {
            var id = Guid.NewGuid();
            Insert(connection, transaction, message with { Id = id, ConversationId = chat.Id, ParentId = parent });
            using var key = Command(connection, transaction, """
                INSERT INTO reply_model_keys(message_id,model_key)
                    SELECT $target,model_key FROM reply_model_keys WHERE message_id=$source;
                """, ("$target", DbId(id)), ("$source", DbId(message.Id)));
            key.ExecuteNonQuery();
            ids.Add(message.Id, id);
            parent = id;
        }
        SetHead(connection, transaction, chat.Id, ids[messageId]);
        transaction.Commit();
        return (chat, ids);
    }

    public void SelectBranch(Guid conversationId, Guid headId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            SELECT 1 FROM messages WHERE id=$head AND conversation_id=$chat;
            """, ("$head", DbId(headId)), ("$chat", DbId(conversationId)));
        if (command.ExecuteScalar() is null)
            throw new InvalidOperationException("This branch is no longer available.");
        SetHead(connection, transaction, conversationId, headId);
        transaction.Commit();
    }

    public void SelectMessage(Guid conversationId, Guid messageId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (ReadPath(connection, transaction, conversationId).Any(message => message.Id == messageId))
            return;

        using var find = Command(connection, transaction, """
            WITH RECURSIVE descendants(id,position) AS (
                SELECT id,position FROM messages WHERE id=$message AND conversation_id=$chat
                UNION ALL
                SELECT m.id,m.position FROM messages m JOIN descendants d ON m.parent_id=d.id
                    WHERE m.conversation_id=$chat
            )
            SELECT id FROM descendants ORDER BY position DESC LIMIT 1;
            """, ("$chat", DbId(conversationId)), ("$message", DbId(messageId)));
        if (find.ExecuteScalar() is not string head)
            throw new InvalidOperationException("This message is no longer available.");
        SetHead(connection, transaction, conversationId, Guid.Parse(head));
        transaction.Commit();
    }

    public IReadOnlyList<ConversationSearchMatch> SearchConversations(string query, Guid? projectId = null, ChatWorkspace? workspace = null)
    {
        query = query.Trim();
        if (query.Length == 0)
            return [];
        using var connection = Open();
        var indexed = query.EnumerateRunes().Take(3).Count() == 3;
        var messageSource = indexed ? "message_search JOIN messages m ON m.position=message_search.rowid" : "messages m";
        var messagePredicate = indexed ? "message_search MATCH $term" : "instr(lower(m.text),lower($query))>0";
        using var search = Command(connection, null, $"""
            SELECT c.id,NULL,c.title,'' FROM conversations c LEFT JOIN conversation_projects cp ON cp.conversation_id=c.id
                WHERE ($project IS NULL OR cp.project_id=$project) AND ($workspace IS NULL OR c.workspace=$workspace) AND instr(lower(c.title),lower($query))>0
                ORDER BY c.updated_at DESC LIMIT 30;
            SELECT c.id,m.id,c.title,m.text FROM {messageSource} JOIN conversations c ON c.id=m.conversation_id
                LEFT JOIN conversation_projects cp ON cp.conversation_id=c.id
                WHERE ($project IS NULL OR cp.project_id=$project) AND ($workspace IS NULL OR c.workspace=$workspace) AND {messagePredicate}
                ORDER BY c.updated_at DESC,m.position DESC LIMIT 60;
            """, ("$query", query), ("$term", "\"" + query.Replace("\"", "\"\"") + "\""), ("$project", DbId(projectId)), ("$workspace", workspace is { } scope ? (int)scope : DBNull.Value));
        using var reader = search.ExecuteReader();
        var results = new List<ConversationSearchMatch>();
        do
        {
            while (reader.Read())
                results.Add(new(Guid.Parse(reader.GetString(0)), reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
                    reader.GetString(2), Preview(reader.GetString(3), query)));
        } while (reader.NextResult());
        return results;
    }

    public TransferConversation ExportConversation(Guid conversationId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var metadata = Command(connection, transaction, "SELECT title,updated_at FROM conversations WHERE id=$chat;",
            ("$chat", DbId(conversationId)));
        string title;
        DateTimeOffset updated;
        using (var reader = metadata.ExecuteReader())
        {
            if (!reader.Read())
                throw new InvalidOperationException("This chat is no longer available.");
            title = reader.GetString(0);
            updated = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
        }
        using var command = Command(connection, transaction, """
            SELECT m.id,m.parent_id,m.role,m.text,m.status,m.model,k.model_key
                FROM messages m LEFT JOIN reply_model_keys k ON m.id=k.message_id
                WHERE m.conversation_id=$chat ORDER BY m.position;
            """, ("$chat", DbId(conversationId)));
        return new(title, updated, ReadMessageRows(command, conversationId)
            .Select(message => new TransferMessage(message.Id, message.ParentId, message.Role, message.Text, message.Status, message.Model))
            .ToArray(), GetHead(connection, transaction, conversationId), ReadWorkspace(connection, transaction, conversationId));
    }

    public IReadOnlyList<Conversation> ImportConversations(IReadOnlyList<TransferConversation> conversations, Guid? projectId = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var imported = new List<Conversation>();
        foreach (var source in conversations)
        {
            var chat = new Conversation(Guid.NewGuid(), source.Title, source.UpdatedAt.ToUniversalTime(), source.Workspace);
            using var insert = Command(connection, transaction,
                "INSERT INTO conversations(id,title,updated_at,workspace) VALUES ($id,$title,$updated,$workspace);",
                ("$id", DbId(chat.Id)), ("$title", chat.Title), ("$updated", Timestamp(chat.UpdatedAt)), ("$workspace", (int)chat.Workspace));
            insert.ExecuteNonQuery();
            if (projectId.HasValue)
                SetProject(connection, transaction, chat.Id, projectId);

            var identities = new Dictionary<Guid, Guid>();
            foreach (var message in source.Messages)
            {
                var id = Guid.NewGuid();
                var status = message.Status == ReplyStatus.Pending ? ReplyStatus.Interrupted : message.Status;
                var parent = message.ParentId is { } parentId ? identities[parentId] : (Guid?)null;
                Insert(connection, transaction, new(id, chat.Id, message.Role, message.Text, status, message.Model, parent));
                identities.Add(message.Id, id);
            }
            if (source.ActiveHead is { } head)
                SetHead(connection, transaction, chat.Id, identities[head]);
            imported.Add(chat);
        }
        transaction.Commit();
        return imported;
    }

    private static IReadOnlyList<ChatMessage> ReadPath(SqliteConnection connection, SqliteTransaction? transaction,
        Guid conversationId, Guid? headId = null)
    {
        using var command = Command(connection, transaction, """
            WITH RECURSIVE path(id,parent_id,role,text,status,model,depth) AS (
                SELECT id,parent_id,role,text,status,model,0 FROM messages WHERE conversation_id=$chat AND
                    id=COALESCE($head,(SELECT head_id FROM conversations WHERE id=$chat))
                UNION ALL
                SELECT m.id,m.parent_id,m.role,m.text,m.status,m.model,p.depth+1 FROM messages m
                    JOIN path p ON p.parent_id=m.id WHERE m.conversation_id=$chat
            )
            SELECT p.id,p.parent_id,p.role,p.text,p.status,p.model,k.model_key
                FROM path p LEFT JOIN reply_model_keys k ON p.id=k.message_id ORDER BY p.depth DESC;
            """, ("$chat", DbId(conversationId)), ("$head", DbId(headId)));
        return ReadMessageRows(command, conversationId);
    }

    private static List<ChatMessage> ReadMessageRows(SqliteCommand command, Guid conversationId)
    {
        using var reader = command.ExecuteReader();
        var messages = new List<ChatMessage>();
        while (reader.Read())
        {
            var role = (ChatRole)reader.GetInt32(2);
            var contents = reader.GetString(3);
            var status = (ReplyStatus)reader.GetInt32(4);
            messages.Add(new(Guid.Parse(reader.GetString(0)), conversationId, role, contents,
                role == ChatRole.Assistant ? ReadReplyStatus(status, contents) : status,
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return messages;
    }

    private static Guid? GetHead(SqliteConnection connection, SqliteTransaction transaction, Guid conversationId)
    {
        using var command = Command(connection, transaction, "SELECT head_id FROM conversations WHERE id=$chat;", ("$chat", DbId(conversationId)));
        return command.ExecuteScalar() is string head ? Guid.Parse(head) : null;
    }

    private static void SetHead(SqliteConnection connection, SqliteTransaction transaction, Guid conversationId, Guid headId)
    {
        using var command = Command(connection, transaction, "UPDATE conversations SET head_id=$head WHERE id=$chat;",
            ("$head", DbId(headId)), ("$chat", DbId(conversationId)));
        command.ExecuteNonQuery();
    }

    private static object DbId(Guid? id) => id?.ToString() ?? (object)DBNull.Value;

    private static string DraftKey(Guid? project, ChatWorkspace workspace)
    {
        var prefix = workspace switch
        {
            ChatWorkspace.Code => "new_code_draft",
            ChatWorkspace.Work => "new_work_draft",
            _ => "new_chat_draft"
        };
        return project is { } id ? $"{prefix}:{id}" : prefix;
    }

    private static string Preview(string contents, string? query = null)
    {
        var position = query is null ? 0 : contents.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var start = Math.Max(0, position - 32);
        if (start > 0 && char.IsLowSurrogate(contents[start]))
            start--;
        var end = Math.Min(contents.Length, start + 110);
        if (end < contents.Length && char.IsHighSurrogate(contents[end - 1]))
            end--;
        return (start > 0 ? "…" : "") + contents[start..end].Replace('\r', ' ').Replace('\n', ' ').Trim() +
            (end < contents.Length ? "…" : "");
    }
}
