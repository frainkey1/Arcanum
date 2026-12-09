using System.IO;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;

internal static class Pass2Checks
{
    public static async Task RunAsync(string directory)
    {
        var database = Path.Combine(directory, "legacy-pass2.sqlite3");
        var chat = Guid.NewGuid();
        var prompt = Guid.NewGuid();
        var answer = Guid.NewGuid();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE conversations(id TEXT PRIMARY KEY, title TEXT NOT NULL, updated_at TEXT NOT NULL);
                CREATE TABLE messages(position INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE,
                    conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                    role INTEGER NOT NULL, text TEXT NOT NULL, status INTEGER NOT NULL, model TEXT);
                INSERT INTO conversations VALUES ($chat,'Original chat','2026-12-05T12:00:00.0000000+00:00');
                INSERT INTO messages(id,conversation_id,role,text,status,model) VALUES
                    ($prompt,$chat,0,'Original prompt',1,NULL),($answer,$chat,1,'Original answer 🙂',1,'Test');
                PRAGMA user_version=1;
                """;
            command.Parameters.AddWithValue("$chat", chat.ToString());
            command.Parameters.AddWithValue("$prompt", prompt.ToString());
            command.Parameters.AddWithValue("$answer", answer.ToString());
            command.ExecuteNonQuery();
        }

        var store = new SqliteConversationStore(database);
        Require(store.ReadMessages(chat).Select(m => m.Id).SequenceEqual([prompt, answer]), "The v1 conversation should survive migration.");
        store.SaveDraft(chat, "Keep this draft 🙂");
        store.SaveDraft(null, "Unsent new chat");
        var reopened = new SqliteConversationStore(database);
        Require(reopened.ReadDraft(chat) == "Keep this draft 🙂" && reopened.ReadDraft(null) == "Unsent new chat",
            "Saved and new-chat drafts should reopen independently.");
        var engine = new Pass2Engine();
        var revised = await new ChatService(store).BranchAsync(chat, prompt, "Revised prompt", engine, null, CancellationToken.None);
        Require(engine.Prompt.Select(m => m.Text).SequenceEqual(["Revised prompt"]), "Editing should send only the selected branch.");
        Require(store.ListBranches(chat).Count == 2 && reopened.ReadMessages(chat)[^1].Id == revised.Id,
            "An edit should create and persist a distinct active branch.");
        var hit = store.SearchConversations("answer 🙂").Single();
        Require(hit.ConversationId == chat && hit.MessageId == answer, "Search should identify the exact message on an inactive branch.");
        store.SelectMessage(chat, answer);
        Require(store.ReadMessages(chat)[^1].Id == answer, "Opening a match should restore the branch containing that message.");
        var regenerated = await new ChatService(store).BranchAsync(chat, answer, null, engine, null, CancellationToken.None);
        Require(store.ListBranches(chat).Count == 3 && reopened.ReadMessages(chat)[^1].Id == regenerated.Id,
            "Regenerating should retain the previous answer as a separate branch.");
        store.SelectBranch(chat, answer);
        Require(reopened.ReadMessages(chat)[^1].Text == "Original answer 🙂", "Selecting an old branch should recover the original answer.");
        var project = store.CreateProject(new("Writing", "Answer concisely.", "Reviewed summary", "Reviewed memory"));
        store.SetConversationProject(chat, project.Id);
        store.SaveDraft(null, "Project draft", project.Id);
        Require(store.ReadDraft(null) == "Unsent new chat" && store.ReadDraft(null, project.Id) == "Project draft" &&
            store.ListProjectConversations(project.Id).Single().Id == chat && store.ListProjectConversations(null).Count == 0,
            "New drafts and conversation lists should respect project scope.");
        var bundle = Path.Combine(directory, "branch-bundle.json");
        ConversationTransfer.WriteBundle(bundle, store.ExportConversation(chat));
        var imported = store.ImportConversations(ConversationTransfer.Read(bundle).Conversations).Single();
        Require(imported.Id != chat && store.ListBranches(imported.Id).Count == 3 &&
            store.ReadMessages(imported.Id)[^1].Text == "Original answer 🙂" && store.GetConversationProject(imported.Id) is null,
            "A round trip should preserve branches and active text without carrying project access into a standalone chat.");
        store.DeleteConversation(imported.Id);
        store.DeleteConversation(chat);
        Require(store.SearchConversations("answer 🙂").Count == 0, "Deleting a conversation should remove its searchable history.");
        Console.WriteLine("Pass 2 migration, drafts, search, editing, regeneration and branch selection passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class Pass2Engine : IChatEngine
    {
        public string Model => "Fixture";
        public IReadOnlyList<PromptMessage> Prompt { get; private set; } = [];

        public async IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Prompt = messages;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return "Branch reply";
        }
    }
}
