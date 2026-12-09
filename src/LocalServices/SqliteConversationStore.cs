using System.Globalization;
using Arcanum.Core;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed partial class SqliteConversationStore : IConversationStore, IDisposable
{
    internal const int LatestSchemaVersion = 2;
    private readonly string connectionString;
    internal string ResearchConnectionString => connectionString;
    private readonly SqliteConnection? temporaryAnchor;
    private readonly bool inMemory;
    private bool disposed;

    public SqliteConversationStore(string databasePath) : this(databasePath, inMemory: false) { }

    public static SqliteConversationStore OpenTemporary() =>
        new($"arcanum-temporary-{Guid.NewGuid():N}", inMemory: true);

    private SqliteConversationStore(string databasePath, bool inMemory)
    {
        this.inMemory = inMemory;
        var source = inMemory ? databasePath : Path.GetFullPath(databasePath);
        if (!inMemory)
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = inMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = inMemory ? SqliteCacheMode.Shared : SqliteCacheMode.Default,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();

        temporaryAnchor = inMemory ? Open() : null;
        try { InitializeSchema(); }
        catch
        {
            temporaryAnchor?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        disposed = true;
        temporaryAnchor?.Dispose();
    }

    private void InitializeSchema()
    {
        using var connection = Open();
        using var version = Command(connection, null, "PRAGMA user_version;");
        var schemaVersion = (long)version.ExecuteScalar()!;
        if (schemaVersion > LatestSchemaVersion)
            throw new InvalidOperationException("This chat database was created by a newer version of the app.");
        if (schemaVersion == LatestSchemaVersion)
        {
            EnsureArchiveSchema(connection, null);
            EnsureReplyModelKeys(connection, null);
            EnsureConversationWorkspace(connection, null);
            return;
        }

        using var journal = Command(connection, null, "PRAGMA journal_mode=WAL;");
        journal.ExecuteScalar();
        using var transaction = connection.BeginTransaction();
        using var create = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS conversations (
                id TEXT PRIMARY KEY, title TEXT NOT NULL, updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS messages (
                position INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
                conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                role INTEGER NOT NULL, text TEXT NOT NULL, status INTEGER NOT NULL, model TEXT
            );
            CREATE INDEX IF NOT EXISTS message_order ON messages(conversation_id, position);
            CREATE UNIQUE INDEX IF NOT EXISTS pending_reply ON messages(conversation_id)
                WHERE role = 1 AND status = 0;
            """);
        create.ExecuteNonQuery();
        UpgradeHistory(connection, transaction);
        CreateProjectSchema(connection, transaction);
        EnsureArchiveSchema(connection, transaction);
        EnsureReplyModelKeys(connection, transaction);
        EnsureConversationWorkspace(connection, transaction);
        transaction.Commit();
    }

    public Conversation CreateConversation(Guid? projectId = null, ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        var conversation = new Conversation(Guid.NewGuid(), "New chat", DateTimeOffset.UtcNow, workspace);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction,
            "INSERT INTO conversations (id, title, updated_at, workspace) VALUES ($id, $title, $updated, $workspace);",
            ("$id", conversation.Id.ToString()), ("$title", conversation.Title),
            ("$updated", Timestamp(conversation.UpdatedAt)), ("$workspace", (int)workspace));
        command.ExecuteNonQuery();
        if (projectId.HasValue)
            SetProject(connection, transaction, conversation.Id, projectId);
        transaction.Commit();
        return conversation;
    }

    public IReadOnlyList<Conversation> ListConversations()
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT id, title, updated_at, workspace FROM conversations ORDER BY updated_at DESC, rowid DESC;");
        return ReadConversationRows(command);
    }

    public void DeleteConversation(Guid conversationId)
    {
        using var connection = Open();
        using var command = Command(connection, null, "DELETE FROM conversations WHERE id=$chat;",
            ("$chat", conversationId.ToString()));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ChatMessage> ReadMessages(Guid conversationId, Guid? headId = null)
    {
        using var connection = Open();
        return ReadPath(connection, null, conversationId, headId);
    }

    public ChatMessage BeginTurn(Guid conversationId, string prompt, string model, bool clearNewDraft = false, Guid? draftProjectId = null,
        bool preserveDraft = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var parent = GetHead(connection, transaction, conversationId);
        var user = new ChatMessage(Guid.NewGuid(), conversationId, ChatRole.User, prompt, ReplyStatus.Completed, null, parent);
        Insert(connection, transaction, user);
        var reply = NewReply(conversationId, model) with { ParentId = user.Id };
        Insert(connection, transaction, reply);
        var title = string.Join(" ", prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length > 60)
        {
            var length = char.IsHighSurrogate(title[59]) ? 59 : 60;
            title = title[..length].TrimEnd() + "…";
        }

        using var update = Command(connection, transaction, """
            UPDATE conversations SET updated_at=$updated, head_id=$head, draft=CASE WHEN $preserve THEN draft ELSE '' END,
                title=CASE WHEN head_id IS NULL THEN $title ELSE title END
                WHERE id=$chat;
            """, ("$updated", Timestamp(DateTimeOffset.UtcNow)), ("$title", title), ("$chat", conversationId.ToString()),
            ("$head", reply.Id.ToString()), ("$preserve", preserveDraft));
        update.ExecuteNonQuery();
        if (clearNewDraft)
        {
            using var clear = Command(connection, transaction, "DELETE FROM workspace_state WHERE key=$key;", ("$key", DraftKey(draftProjectId, ReadWorkspace(connection, transaction, conversationId))));
            clear.ExecuteNonQuery();
        }
        transaction.Commit();
        return reply;
    }

    public ChatMessage BeginRetry(Guid conversationId, string model, Guid? emptyReplyId = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var path = ReadPath(connection, transaction, conversationId);
        var previous = path.LastOrDefault(message => message.Role == ChatRole.Assistant &&
            (!emptyReplyId.HasValue || message.Id == emptyReplyId));
        if (previous is null)
            throw new InvalidOperationException("This reply is no longer available.");

        var reply = NewReply(conversationId, model);
        if (previous.Status == ReplyStatus.Empty)
        {
            if (path.SkipWhile(message => message.Id != previous.Id).Skip(1).FirstOrDefault()?.Role == ChatRole.Assistant)
                throw new InvalidOperationException("This turn already has another reply.");
            reply = reply with { Id = previous.Id, ParentId = previous.ParentId };
            using var restart = Command(connection, transaction, """
                UPDATE messages SET text='', status=$pending, model=$model WHERE id=$id;
                """, ("$pending", (int)ReplyStatus.Pending), ("$model", model), ("$id", previous.Id.ToString()));
            restart.ExecuteNonQuery();
            using var clearKey = Command(connection, transaction, "DELETE FROM reply_model_keys WHERE message_id=$id;",
                ("$id", DbId(previous.Id)));
            clearKey.ExecuteNonQuery();
        }
        else
        {
            if (emptyReplyId.HasValue || previous.Status is not
                (ReplyStatus.Stopped or ReplyStatus.Interrupted or ReplyStatus.Failed or ReplyStatus.Limited))
                throw new InvalidOperationException("This reply is no longer available to retry.");
            reply = reply with { ParentId = previous.Id };
            Insert(connection, transaction, reply);
            SetHead(connection, transaction, conversationId, reply.Id);
        }
        Touch(connection, transaction, conversationId);
        transaction.Commit();
        return reply;
    }

    public void SaveReply(ChatMessage reply)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE messages SET text=$text,status=$status
                WHERE id=$id AND conversation_id=$chat AND role=1 AND status=0;
            """, ("$text", reply.Text), ("$status", (int)reply.Status), ("$id", reply.Id.ToString()),
            ("$chat", reply.ConversationId.ToString()));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("The reply is no longer pending.");
        if (reply.ModelKey is { } key)
        {
            using var saveKey = Command(connection, transaction,
                "INSERT OR IGNORE INTO reply_model_keys(message_id, model_key) VALUES ($id, $key);",
                ("$id", DbId(reply.Id)), ("$key", key));
            saveKey.ExecuteNonQuery();
        }
        if (reply.Status != ReplyStatus.Pending)
            Touch(connection, transaction, reply.ConversationId);
        transaction.Commit();
    }

    public int RecoverInterruptedReplies()
    {
        using var connection = Open();
        using var command = Command(connection, null, "UPDATE messages SET status=$interrupted WHERE role=1 AND status=0;",
            ("$interrupted", (int)ReplyStatus.Interrupted));
        return command.ExecuteNonQuery();
    }

    private static void EnsureReplyModelKeys(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, """
            CREATE TABLE IF NOT EXISTS reply_model_keys (
                message_id TEXT PRIMARY KEY REFERENCES messages(id) ON DELETE CASCADE,
                model_key TEXT NOT NULL
            );
            """);
        command.ExecuteNonQuery();
    }

    private static ReplyStatus ReadReplyStatus(ReplyStatus status, string text) =>
        status == ReplyStatus.Completed && string.IsNullOrWhiteSpace(text) ? ReplyStatus.Empty : status;

    private static ChatMessage NewReply(Guid conversationId, string model) =>
        new(Guid.NewGuid(), conversationId, ChatRole.Assistant, "", ReplyStatus.Pending, model);

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, ChatMessage message)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO messages (id, conversation_id, role, text, status, model, parent_id)
            VALUES ($id,$chat,$role,$text,$status,$model,$parent);
            """, ("$id", message.Id.ToString()), ("$chat", message.ConversationId.ToString()),
            ("$role", (int)message.Role), ("$text", message.Text), ("$status", (int)message.Status),
            ("$model", message.Model is null ? DBNull.Value : message.Model), ("$parent", DbId(message.ParentId)));
        command.ExecuteNonQuery();
    }

    private static void Touch(SqliteConnection connection, SqliteTransaction transaction, Guid conversationId)
    {
        using var command = Command(connection, transaction, "UPDATE conversations SET updated_at=$updated WHERE id=$chat;",
            ("$updated", Timestamp(DateTimeOffset.UtcNow)), ("$chat", conversationId.ToString()));
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            if (inMemory)
            {
                using var setup = Command(connection, null, "PRAGMA temp_store=MEMORY;");
                setup.ExecuteNonQuery();
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string text, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command;
    }

    private static string Timestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);
}
