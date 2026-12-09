using System.IO;
using System.Text.Json;
using Arcanum.Core;
using Arcanum.LocalServices;

internal static class ProjectDeletionChecks
{
    public static async Task RunAsync(string scratch)
    {
        var data = Directory.CreateDirectory(Path.Combine(scratch, $"delete-project-{Guid.NewGuid():N}")).FullName;
        var chats = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3"));
        var teamStore = new TeamWorkspaceStore(data);
        var project = chats.CreateProject(new ProjectDetails("Delete fixture"));
        var other = chats.CreateProject(new ProjectDetails("Keep fixture"));
        var chat = chats.CreateConversation();
        chats.SetConversationProject(chat.Id, project.Id);
        var state = teamStore.Open(project.Id, project.Name);
        var external = Directory.CreateDirectory(Path.Combine(data, "existing"));
        var worktree = Directory.CreateDirectory(Path.Combine(external.FullName, $"sample-team-{Guid.NewGuid():N}"));
        File.WriteAllText(Path.Combine(worktree.FullName, ".git"), "gitdir: fixture");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(state.Folder)!, "team.json"),
            JsonSerializer.Serialize(new { state.ProjectId, state.ProjectName, Folder = worktree.FullName, Method = "Git worktree" }));
        state = teamStore.Open(project.Id, project.Name);
        state.Folder = external.FullName;
        state.Method = "Direct folder";
        teamStore.Save(state);
        var exports = Directory.CreateDirectory(Path.Combine(data, "ProjectFiles", project.Id.ToString("N")));
        var otherState = teamStore.Open(other.Id, other.Name);
        teamStore.Save(otherState);
        var deletion = new ProjectDeletion(data, teamStore);
        var folders = deletion.GetFolders(project.Id);
        Require(folders.Contains(worktree.FullName) && folders.Contains(exports.FullName) &&
            folders.Contains(Path.GetDirectoryName(teamStore.DefaultFolder(project.Id))!), "All project-created folders are discovered after switching folders.");
        Require(!folders.Contains(external.FullName) && !folders.Contains(Path.GetDirectoryName(otherState.Folder)!),
            "Attached folders and other projects are preserved.");

        otherState.Folder = worktree.FullName;
        otherState.Method = "Direct folder";
        teamStore.Save(otherState);
        Require(!deletion.GetFolders(project.Id).Contains(worktree.FullName), "A folder in use by another project is preserved.");
        var originalSource = Path.Combine(external.FullName, "original.txt");
        File.WriteAllText(originalSource, "An original research source.");
        var research = new ProjectResearchStore(chats, data);
        var source = await research.ImportSourceAsync(project.Id, originalSource, default);
        var otherSource = await research.ImportSourceAsync(other.Id, originalSource, default);
        var sourceCopy = research.GetSnapshotPath(project.Id, source.EditionId);
        var otherCopy = research.GetSnapshotPath(other.Id, otherSource.EditionId);
        Require(research.ListProjectSnapshotFiles(project.Id).SequenceEqual([sourceCopy]),
            "Only the deleted project's source copies are selected for recycling.");
        deletion.Recycle([], [sourceCopy]);
        Require(!File.Exists(sourceCopy) && File.Exists(originalSource) && File.Exists(otherCopy),
            "Recycling an imported copy preserves the original and the other project's copy.");

        chats.DeleteProject(project.Id);
        Require(chats.GetProject(project.Id) is null && chats.GetConversationProject(chat.Id) is null &&
            chats.ListConversations().Any(item => item.Id == chat.Id) && chats.GetProject(other.Id) is not null,
            "Deleting a project detaches its chats and preserves other projects.");
        Console.WriteLine("Project deletion ownership, legacy worktree tracking, shared folders and chat preservation passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
