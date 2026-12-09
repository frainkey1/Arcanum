namespace Arcanum.Core;

public enum ChatRole { User, Assistant, System }
public enum ReplyStatus { Pending, Completed, Stopped, Interrupted, Failed, Empty, Limited }

public sealed class ReplyLimitException() : Exception("The reply reached the generation limit.");

public enum ChatWorkspace { Chat, Code, Work }

public sealed record Conversation(Guid Id, string Title, DateTimeOffset UpdatedAt, ChatWorkspace Workspace = ChatWorkspace.Chat);
public sealed record ChatMessage(
    Guid Id, Guid ConversationId, ChatRole Role, string Text, ReplyStatus Status, string? Model, Guid? ParentId = null,
    string? ModelKey = null)
{
    public const string GeneratedImageModel = "Z-Image-Turbo (image)";
}

public sealed record ConversationBranch(Guid HeadId, string Preview, bool IsActive);

public sealed record ConversationSearchMatch(Guid ConversationId, Guid? MessageId, string Title, string Snippet);

public sealed record PromptMessage(ChatRole Role, string Text);

public interface IChatEngine
{
    string Model { get; }
    string? ModelKey => null;
    IAsyncEnumerable<string> StreamAsync(IReadOnlyList<PromptMessage> messages, CancellationToken cancellationToken);
}

public interface IConversationStore
{
    Conversation CreateConversation(Guid? projectId = null, ChatWorkspace workspace = ChatWorkspace.Chat);
    IReadOnlyList<Conversation> ListConversations();
    void DeleteConversation(Guid conversationId);
    IReadOnlyList<ChatMessage> ReadMessages(Guid conversationId, Guid? headId = null);
    ChatMessage BeginTurn(Guid conversationId, string prompt, string model, bool clearNewDraft = false, Guid? draftProjectId = null,
        bool preserveDraft = false);
    ChatMessage BeginRetry(Guid conversationId, string model, Guid? emptyReplyId = null);
    void SaveReply(ChatMessage reply);
    int RecoverInterruptedReplies();
    string ReadDraft(Guid? conversationId, Guid? draftProjectId = null, ChatWorkspace workspace = ChatWorkspace.Chat);
    void SaveDraft(Guid? conversationId, string draft, Guid? draftProjectId = null, ChatWorkspace workspace = ChatWorkspace.Chat);
    IReadOnlyList<ConversationBranch> ListBranches(Guid conversationId);
    ChatMessage BeginBranch(Guid conversationId, Guid messageId, string? editedPrompt, string model);
    void SelectBranch(Guid conversationId, Guid headId);
    (Conversation Chat, IReadOnlyDictionary<Guid, Guid> MessageIds) ForkConversation(Guid conversationId, Guid messageId);
    void SelectMessage(Guid conversationId, Guid messageId);
    IReadOnlyList<ConversationSearchMatch> SearchConversations(string query, Guid? projectId = null, ChatWorkspace? workspace = null);
    TransferConversation ExportConversation(Guid conversationId);
    IReadOnlyList<Conversation> ImportConversations(IReadOnlyList<TransferConversation> conversations, Guid? projectId = null);
}
