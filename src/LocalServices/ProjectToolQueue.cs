using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

public enum ProjectToolKind { List, Read, Search, Edit, GitStatus, GitDiff, Command, Plugin, Create }
public enum ProjectToolStatus { Pending, Running, Completed, Failed, Denied, Interrupted }
public enum ScopedToolDecision { ApproveOnce, ApproveForScope, Deny }

public sealed record ProjectToolProposal(Guid Id, Guid ProjectId, Guid? ChatId, ProjectToolKind Kind, string Folder, string Target,
    string Expected, string Input, ProjectToolStatus Status, string Result, DateTimeOffset Created, string? BaseRevision = null,
    Guid? TeamRunId = null, bool FullAccess = false)
{
    public ProjectCapability Capability => CapabilityFor(Kind);

    public static ProjectCapability CapabilityFor(ProjectToolKind kind) => kind switch
    {
        ProjectToolKind.Edit or ProjectToolKind.Create => ProjectCapability.FileWrite,
        ProjectToolKind.Command or ProjectToolKind.GitStatus or ProjectToolKind.GitDiff => ProjectCapability.Command,
        ProjectToolKind.Plugin => ProjectCapability.Plugin,
        _ => ProjectCapability.FileRead
    };

    public string Resource
    {
        get
        {
            var scope = JsonSerializer.Serialize(new { Kind, Folder, Target, Expected, Input, BaseRevision });
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
            return $"{Kind} {Target} [{digest}]";
        }
    }
}

public sealed class ProjectToolApprovalScope(Guid projectId, Guid? chatId, Guid? teamRunId = null)
{
    private readonly HashSet<string> approved = new(StringComparer.Ordinal);

    public bool Allows(ProjectToolProposal proposal) => Owns(proposal) && approved.Contains(proposal.Resource);

    public void Remember(ProjectToolProposal proposal)
    {
        if (!Owns(proposal))
            throw new InvalidOperationException("This proposal belongs to a different approval scope.");
        approved.Add(proposal.Resource);
    }

    private bool Owns(ProjectToolProposal proposal) =>
        (chatId is not null || teamRunId is not null) && proposal.ProjectId == projectId &&
        proposal.ChatId == chatId && proposal.TeamRunId == teamRunId;
}

public sealed class ProjectToolQueue(string dataDirectory)
{
    private readonly string directory = Path.Combine(dataDirectory, "project-tools");
    private readonly object gate = new();

    public IReadOnlyList<ProjectToolProposal> List(Guid projectId)
    {
        lock (gate)
            return Read(projectId).AsEnumerable().Reverse().ToArray();
    }

    public ProjectToolProposal Enqueue(Guid projectId, Guid? chatId, ProjectToolKind kind,
        string folder, string target, string expected = "", string input = "", string? baseRevision = null,
        Guid? teamRunId = null, bool fullAccess = false)
    {
        var proposal = new ProjectToolProposal(Guid.NewGuid(), projectId, chatId, kind, folder, target,
            expected, input, ProjectToolStatus.Pending, "", DateTimeOffset.Now, baseRevision, teamRunId, fullAccess);
        lock (gate)
        {
            var entries = Read(projectId);
            entries.Add(proposal);
            Write(projectId, entries);
        }
        return proposal;
    }

    public ProjectToolProposal Start(Guid projectId, Guid id) => Transition(projectId, id, ProjectToolStatus.Pending, ProjectToolStatus.Running, "");
    public ProjectToolProposal Deny(Guid projectId, Guid id) => Transition(projectId, id, ProjectToolStatus.Pending, ProjectToolStatus.Denied, "Denied.");
    public ProjectToolProposal CancelPending(Guid projectId, Guid id) =>
        Transition(projectId, id, ProjectToolStatus.Pending, ProjectToolStatus.Interrupted, "Stopped before execution.");
    public ProjectToolProposal Finish(Guid projectId, Guid id, ProjectToolStatus status, string result) =>
        Transition(projectId, id, ProjectToolStatus.Running, status, result);

    public void Recover()
    {
        lock (gate)
        {
            if (!Directory.Exists(directory))
                return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id))
                    continue;
                var entries = Read(id);
                if (entries.All(item => item.Status != ProjectToolStatus.Running &&
                    !(item.Status == ProjectToolStatus.Pending && item.TeamRunId is not null)))
                    continue;
                Write(id, entries.Select(item => item.Status switch
                {
                    ProjectToolStatus.Running => item with { Status = ProjectToolStatus.Interrupted, Result = "The app closed during execution. Review the effect before proposing it again." },
                    ProjectToolStatus.Pending when item.TeamRunId is not null => item with { Status = ProjectToolStatus.Interrupted, Result = "The app closed before the team proposal ran." },
                    _ => item
                }).ToList());
            }
        }
    }

    private ProjectToolProposal Transition(Guid projectId, Guid id, ProjectToolStatus required, ProjectToolStatus status, string result)
    {
        lock (gate)
        {
            var entries = Read(projectId);
            var index = entries.FindIndex(entry => entry.Id == id && entry.ProjectId == projectId);
            if (index < 0 || entries[index].Status != required)
                throw new InvalidOperationException("The tool proposal is no longer in the expected state.");
            var updated = entries[index] with { Status = status, Result = result.Length > 12000 ? result[..12000] : result };
            entries[index] = updated;
            Write(projectId, entries);
            return updated;
        }
    }

    public string? GetSavedProjectFile(Guid projectId)
    {
        var file = FilePath(projectId);
        return File.Exists(file) ? file : null;
    }

    private string FilePath(Guid projectId) => Path.Combine(directory, projectId.ToString("N") + ".json");

    private List<ProjectToolProposal> Read(Guid projectId)
    {
        var path = FilePath(projectId);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<ProjectToolProposal>>(File.ReadAllText(path)) ?? [] : [];
    }

    private void Write(Guid projectId, List<ProjectToolProposal> entries) => ProjectToolPersistence.Write(FilePath(projectId), entries);
}
