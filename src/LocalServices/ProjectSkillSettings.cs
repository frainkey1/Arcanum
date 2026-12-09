using System.Text.Json;
using Arcanum.Core;

namespace Arcanum.LocalServices;

public sealed record SkillUse(Guid ChatId, Guid ReplyId, string Name, string Version, DateTimeOffset When);

public sealed class ProjectSkillSettings(string directory)
{
    private readonly string path = Path.Combine(directory, "project-skills.json");

    public string? GetSelection(Guid? chatId, Guid? projectId, ChatWorkspace? workspace = null)
    {
        var state = Read();
        if (chatId is { } chat && state.Chats.TryGetValue(chat, out var choice))
            return choice;
        if (projectId is not { } project)
            return null;
        if (workspace is { } mode && state.WorkspaceProjects.GetValueOrDefault(mode)?.TryGetValue(project, out var scoped) == true)
            return scoped;
        return state.Projects.GetValueOrDefault(project);
    }

    public void SetChat(Guid chatId, string? skillId)
    {
        var state = Read();
        state.Chats[chatId] = skillId;
        ProjectToolPersistence.Write(path, state);
    }

    public void SetProject(Guid projectId, string? skillId, ChatWorkspace? workspace = null)
    {
        var state = Read();
        if (workspace is { } mode)
        {
            if (!state.WorkspaceProjects.TryGetValue(mode, out var defaults))
                state.WorkspaceProjects[mode] = defaults = [];
            defaults[projectId] = skillId;
        }
        else
            state.Projects[projectId] = skillId;
        ProjectToolPersistence.Write(path, state);
    }

    public void Record(SkillUse use)
    {
        var state = Read();
        state.Uses.Add(use);
        if (state.Uses.Count > 2000)
            state.Uses.RemoveAt(0);
        ProjectToolPersistence.Write(path, state);
    }

    public string? GetProjectModel(Guid projectId) => Read().Models.GetValueOrDefault(projectId);

    public void SetProjectModel(Guid projectId, string? path)
    {
        var state = Read();
        if (path is null)
            state.Models.Remove(projectId);
        else
            state.Models[projectId] = path;
        ProjectToolPersistence.Write(this.path, state);
    }

    public IReadOnlyList<SkillUse> ReadUses(Guid chatId) => Read().Uses.Where(row => row.ChatId == chatId).Reverse().ToArray();

    private State Read() => File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new State() : new State();

    private sealed class State
    {
        public State() { }
        public Dictionary<Guid, string> Models { get; init; } = [];
        public Dictionary<Guid, string?> Chats { get; init; } = [];
        public Dictionary<Guid, string?> Projects { get; init; } = [];
        public Dictionary<ChatWorkspace, Dictionary<Guid, string?>> WorkspaceProjects { get; init; } = [];
        public List<SkillUse> Uses { get; init; } = [];
    }
}
