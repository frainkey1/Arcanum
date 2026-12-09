using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed class TeamState
{
    public Guid ProjectId { get; set; }
    public string ProjectName { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool FolderAuthorized { get; set; }
    public string Method { get; set; } = "Team folder";
    public List<string> CreatedWorktrees { get; set; } = [];
    public string Objective { get; set; } = "";
    public Guid? SupervisorId { get; set; }
    public List<TeamRole> Roles { get; set; } = [];
    public List<TeamTask> Tasks { get; set; } = [];
    public List<TeamActivity> Activity { get; set; } = [];
    public string CommandPath { get; set; } = "";
    public string CommandArguments { get; set; } = "";
    public bool CommandAuthorized { get; set; }
}

public sealed record TeamRole(Guid Id, string Name, string ModelPath, string Instructions, bool CanWrite, bool CanRun);
public sealed record TeamModelChoice(string Path, string Name);

public sealed class TeamTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Brief { get; set; } = "";
    public Guid RoleId { get; set; }
    public List<Guid> DependsOn { get; set; } = [];
    public string Status { get; set; } = "Queued";
    public string Result { get; set; } = "";
    public Guid? PendingProposalId { get; set; }
}

public sealed record TeamActivity(string Kind, string Author, string Text, DateTimeOffset When);

public sealed class TeamWorkspaceStore(string dataDirectory)
{
    private readonly string root = Path.Combine(dataDirectory, "team-workspaces");

    public string DefaultFolder(Guid projectId) => Path.Combine(root, projectId.ToString("N"), "files");

    public TeamState Open(Guid projectId, string projectName)
    {
        var state = ReadState(projectId);
        if (state is null)
        {
            var folder = Directory.CreateDirectory(DefaultFolder(projectId)).FullName;
            state = new TeamState { ProjectId = projectId, Folder = folder, FolderAuthorized = true };
        }

        state.ProjectName = projectName;
        foreach (var task in state.Tasks.Where(task => task.Status == "Running"))
            task.Status = "Paused";
        return state;
    }

    public void Save(TeamState state)
    {
        TrackCurrentWorktree(state);
        Write(StatePath(state.ProjectId), state);
    }

    internal TeamState? ReadState(Guid projectId)
    {
        var state = Read<TeamState>(StatePath(projectId));
        if (state is not null)
            TrackCurrentWorktree(state);
        return state;
    }

    internal IEnumerable<TeamState> ReadStates() => Directory.Exists(root)
        ? Directory.EnumerateDirectories(root)
            .Select(folder => Guid.TryParseExact(Path.GetFileName(folder), "N", out var projectId) ? ReadState(projectId) : null)
            .OfType<TeamState>()
        : [];

    public IReadOnlyList<TeamState> GetTeams() => ReadStates()
        .Where(state => state.Roles.Count > 0)
        .OrderBy(state => state.ProjectName, StringComparer.CurrentCultureIgnoreCase)
        .ToArray();

    private static void TrackCurrentWorktree(TeamState state)
    {
        if (state.Method == "Git worktree" && IsWorktreeFolder(state.Folder) &&
            !state.CreatedWorktrees.Contains(state.Folder, StringComparer.OrdinalIgnoreCase))
            state.CreatedWorktrees.Add(state.Folder);
    }

    internal static bool IsWorktreeFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return false;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var suffix = name.LastIndexOf("-team-", StringComparison.OrdinalIgnoreCase);
        return suffix > 0 && Guid.TryParseExact(name[(suffix + 6)..], "N", out _) && File.Exists(Path.Combine(path, ".git"));
    }

    public IReadOnlyList<TeamRole> GetRoles() => Read<List<TeamRole>>(Path.Combine(root, "roles.json")) ?? [];

    public void SaveRole(TeamRole role)
    {
        var roles = GetRoles().Where(item => item.Id != role.Id).Append(role).ToArray();
        Write(Path.Combine(root, "roles.json"), roles);
    }

    private string StatePath(Guid projectId) => Path.Combine(root, projectId.ToString("N"), "team.json");

    private static T? Read<T>(string path)
    {
        if (!File.Exists(path))
            return default;
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"The saved team workspace could not be read at {path}.", error);
        }
    }

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(value));
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
