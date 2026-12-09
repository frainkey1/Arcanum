namespace Arcanum.Core;

public sealed record ChatProject(Guid Id, string Name, string Instructions, string Summary, string ReviewedMemory);

public sealed record ProjectDetails(string Name, string Instructions = "", string Summary = "", string ReviewedMemory = "");

public interface IProjectStore
{
    IReadOnlyList<ChatProject> ListProjects();
    ChatProject? GetProject(Guid projectId);
    ChatProject CreateProject(ProjectDetails details);
    ChatProject UpdateProject(Guid projectId, ProjectDetails details);
    void DeleteProject(Guid projectId);

    ChatProject? GetConversationProject(Guid conversationId);
    void SetConversationProject(Guid conversationId, Guid? projectId);

    // A null project ID selects standalone conversations only.
    IReadOnlyList<Conversation> ListProjectConversations(Guid? projectId);
}
