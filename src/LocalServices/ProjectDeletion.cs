using Microsoft.VisualBasic.FileIO;

namespace Arcanum.LocalServices;

public sealed class ProjectDeletion(string dataDirectory, TeamWorkspaceStore teams)
{
    public IReadOnlyList<string> GetFolders(Guid projectId)
    {
        var state = teams.ReadState(projectId);
        var sharedFolders = teams.ReadStates().Where(team => team.ProjectId != projectId && Path.IsPathFullyQualified(team.Folder))
            .Select(team => Path.TrimEndingDirectorySeparator(Path.GetFullPath(team.Folder))).ToArray();
        var worktrees = (state?.CreatedWorktrees ?? [])
            .Where(TeamWorkspaceStore.IsWorktreeFolder)
            .OrderByDescending(path => path.Length);
        var candidates = worktrees.Concat([
            Path.Combine(dataDirectory, "ProjectFiles", projectId.ToString("N")),
            Path.GetDirectoryName(teams.DefaultFolder(projectId))!
        ]);
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(path => Directory.Exists(path) && !sharedFolders.Any(other => IsWithin(path, other)))
            .ToArray();
    }

    public void Recycle(IReadOnlyList<string> folders, IReadOnlyList<string> sourceCopies)
    {
        // Validate the locations before moving anything. The files share a directory
        // with other projects, so recycle only the copies selected by the database.
        foreach (var path in folders)
            _ = new TeamFolderTools(path);
        foreach (var path in sourceCopies)
        {
            _ = new TeamFolderTools(Path.GetDirectoryName(path)!);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"A linked source copy could not be moved safely. {path}");
        }

        foreach (var path in sourceCopies)
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
        foreach (var path in folders)
            FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
    }

    private static bool IsWithin(string parent, string path) =>
        string.Equals(parent, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
