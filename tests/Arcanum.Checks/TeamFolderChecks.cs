using System.IO;
using Arcanum.LocalServices;

internal static class TeamFolderChecks
{
    public static async Task RunAsync(string scratch)
    {
        var fixture = Path.Combine(scratch, "team-folder-check-" + Guid.NewGuid().ToString("N"));
        var project = Directory.CreateDirectory(Path.Combine(fixture, "project")).FullName;
        var folder = new TeamFolderTools(project);
        Require(folder.ListFiles() == "No project files yet.", "Empty folders must work without a Git repository.");

        const string relative = "src/example text.txt";
        const string first = "A café file\r\n";
        const string replacement = "Updated text\n";
        await folder.WriteAsync(relative, first, CancellationToken.None);
        Require(await folder.ReadAsync(relative, CancellationToken.None) == first, "Project files must round-trip UTF-8.");
        await folder.WriteAsync(relative, replacement, CancellationToken.None);
        Require(await folder.ReadAsync(relative, CancellationToken.None) == replacement,
            "Replacing a file must preserve the exact new contents.");

        var git = Directory.CreateDirectory(Path.Combine(project, ".git"));
        var build = Directory.CreateDirectory(Path.Combine(project, "bin"));
        File.WriteAllText(Path.Combine(git.FullName, "config"), "fixture");
        File.WriteAllText(Path.Combine(build.FullName, "intermediate.txt"), "fixture");
        var files = folder.ListFiles().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Require(files.SequenceEqual([Path.Combine("src", "example text.txt")]),
            "File discovery must return relative paths and omit repository metadata and build output.");

        foreach (var path in new[] { "../escape.txt", ".git/config", "src/example text.txt:alternate", "CON.txt",
            Path.Combine(fixture, "outside.txt") })
        {
            await RejectAsync<ArgumentException>(() => folder.WriteAsync(path, "outside", CancellationToken.None));
            await RejectAsync<ArgumentException>(() => folder.ReadAsync(path, CancellationToken.None));
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await RejectAsync<OperationCanceledException>(() => folder.WriteAsync(relative, first, cancelled.Token));
        Require(await folder.ReadAsync(relative, CancellationToken.None) == replacement,
            "Cancelled writes must preserve the existing file.");

        var outside = Directory.CreateDirectory(Path.Combine(fixture, "outside")).FullName;
        var sentinel = Path.Combine(outside, "original.txt");
        File.WriteAllText(sentinel, "original");
        var link = Path.Combine(project, "linked");
        try { Directory.CreateSymbolicLink(link, outside); }
        catch (IOException) when (!Directory.Exists(link)) { link = ""; }
        catch (UnauthorizedAccessException) when (!Directory.Exists(link)) { link = ""; }
        if (link.Length > 0)
        {
            await RejectAsync<IOException>(() => folder.ReadAsync("linked/original.txt", CancellationToken.None));
            await RejectAsync<IOException>(() => folder.WriteAsync("linked/original.txt", "escaped", CancellationToken.None));
            Require(File.ReadAllText(sentinel) == "original", "Linked directories must not allow writes outside the project.");
        }

        await folder.ReplaceAsync(relative, "Updated", "Edited", CancellationToken.None);
        Require(await folder.ReadAsync(relative, CancellationToken.None) == "Edited text\n", "An exact edit preserves surrounding text.");
        await RejectAsync<IOException>(() => folder.ReplaceAsync(relative, "missing", "value", CancellationToken.None));
        await RejectAsync<IOException>(() => folder.WriteAsync(relative, "unexpected", CancellationToken.None, createOnly: true));

        var repository = Directory.CreateDirectory(Path.Combine(fixture, "repository")).FullName;
        var repositoryTools = new TeamFolderTools(repository);
        await RunGitAsync(repositoryTools, ["init", "--quiet"]);
        File.WriteAllText(Path.Combine(repository, "tracked.txt"), "From Git");
        await RunGitAsync(repositoryTools, ["add", "tracked.txt"]);
        await RunGitAsync(repositoryTools, ["-c", "user.email=checks@example.invalid", "-c", "user.name=Arcanum checks",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Fixture"]);
        var worktree = await TeamFolderTools.CreateWorktreeAsync(repository, Path.Combine(fixture, "worktree"), CancellationToken.None);
        var checkout = new TeamFolderTools(worktree);
        Require(await checkout.ReadAsync("tracked.txt", CancellationToken.None) == "From Git", "Worktree checks out the repository HEAD.");
        await checkout.ReplaceAsync("tracked.txt", "From Git", "From the team", CancellationToken.None);
        Require(File.ReadAllText(Path.Combine(repository, "tracked.txt")) == "From Git", "Worktree edits do not touch the original checkout.");

        Console.WriteLine("Team folder reads, writes, discovery, cancellation, path validation, commands and Git worktree isolation passed.");
    }

    private static async Task RunGitAsync(TeamFolderTools folder, string[] args)
    {
        var response = await folder.RunAsync("git", args, CancellationToken.None);
        Require(response.Split('\n', 2)[0].TrimEnd('\r') == "Exit code 0", response);
    }

    private static async Task RejectAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

