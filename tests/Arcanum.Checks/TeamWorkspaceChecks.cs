using System.IO;
using System.Text.Json;
using Arcanum.LocalServices;

internal static class TeamWorkspaceChecks
{
    public static async Task RunAsync(string scratch)
    {
        var store = new TeamWorkspaceStore(Path.Combine(scratch, $"team-{Guid.NewGuid():N}"));
        var project = Guid.NewGuid();
        var state = store.Open(project, "Notes app");
        Require(state.FolderAuthorized && Directory.Exists(state.Folder), "Projects open with their own authorized team folder.");
        var lead = new TeamRole(Guid.NewGuid(), "Lead", "lead.gguf", "", false, false);
        var coder = new TeamRole(Guid.NewGuid(), "Developer", "code.gguf", "", true, false);
        var reviewer = new TeamRole(Guid.NewGuid(), "Reviewer", "review.gguf", "", false, false);
        state.Roles.AddRange([lead, coder, reviewer]);
        state.SupervisorId = lead.Id;
        store.SaveRole(coder);
        Require(store.GetRoles().Single() == coder, "A reusable role persists.");
        var turns = new Queue<(Guid Role, string Reply)>(
        [
            (lead.Id, Answer("finish", "I will coordinate.", assignments:
            [
                new { role = coder.Name, title = "Implement", brief = "Create the greeting file", after = Array.Empty<int>() },
                new { role = reviewer.Name, title = "Review", brief = "Read the greeting file", after = new[] { 1 } }
            ])),
            (coder.Id, Answer("write", path: "hello.txt", content: "Hello team.")),
            (coder.Id, Answer("finish", "Created hello.txt.")),
            (reviewer.Id, Answer("read", path: "hello.txt")),
            (reviewer.Id, Answer("finish", "Read hello.txt.")),
            (lead.Id, Answer("finish", "The developer wrote the file and the reviewer read it."))
        ]);

        var completedModelMessages = 0;
        var runner = new TeamWorkspaceRunner((role, _, request, _) =>
        {
            var turn = turns.Dequeue();
            Require(turn.Role == role.Id, "The model role runs in dependency order.");
            if (role == reviewer && turns.Count == 1)
                Require(request.Contains("Hello team.", StringComparison.Ordinal), "The reviewer sees actual file contents.");
            return Task.FromResult(turn.Reply);
        }, modelMessageCompleted: () => completedModelMessages++);
        Require(TeamWorkspaceRunner.ResponseSchema.ValueKind == JsonValueKind.Object, "The response schema can be used by the runtime.");
        await runner.RunAsync(state, null, "Build a greeting file and review it.", () => store.Save(state), default);
        Require(completedModelMessages == 4, "Only completed user-visible model messages are reported, once each.");
        Require(turns.Count == 0 && File.ReadAllText(Path.Combine(state.Folder, "hello.txt")) == "Hello team.", "The team edits the project.");
        var restored = store.Open(project, "Notes app");
        Require(restored.Tasks.Count == 2 && restored.Tasks.All(item => item.Status == "Completed") &&
            restored.Tasks[1].DependsOn.Single() == restored.Tasks[0].Id, "Tasks and dependencies survive reopening.");
        Require(restored.Activity.Count(item => item.Kind == "File") == 2 && store.GetTeams().Single().Roles.Count == 3,
            "Project file activity and reusable rosters survive reopening.");

        var denied = new Queue<string>([Answer("write", path: "denied.txt", content: "Denied"), Answer("finish", "Done.")]);
        await new TeamWorkspaceRunner((_, _, _, _) => Task.FromResult(denied.Dequeue()))
            .RunAsync(state, reviewer.Id, "Try to write", () => store.Save(state), default);
        Require(state.Tasks.Last().Status == "Blocked" && !File.Exists(Path.Combine(state.Folder, "denied.txt")),
            "A reviewer cannot write without the role grant.");

        using var cancellation = new CancellationTokenSource();
        try
        {
            await new TeamWorkspaceRunner((_, _, _, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult("");
            }).RunAsync(state, coder.Id, "Pause this task", () => store.Save(state), cancellation.Token);
            throw new InvalidOperationException("Cancellation must interrupt the run.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }

        restored = store.Open(project, "Notes app");
        Require(restored.Tasks.Last().Status == "Paused", "A stopped task persists as paused.");
        await new TeamWorkspaceRunner((_, _, _, _) => Task.FromResult(Answer("finish", "Resumed.")))
            .RunAsync(restored, null, "", () => store.Save(restored), default);
        Require(restored.Tasks.Last().Status == "Completed", "A stopped task can resume.");

        var queue = new ProjectToolQueue(Path.GetDirectoryName(state.Folder)!);
        var createReplies = new Queue<string>([Answer("write", path: "proposal.txt", content: "Staged"), Answer("finish", "Reviewed the result.")]);
        var reviewRunner = new TeamWorkspaceRunner((_, _, _, _) => Task.FromResult(createReplies.Dequeue()),
            proposeEffect: (workspace, kind, target, expected, input) =>
                Task.FromResult(queue.Enqueue(workspace.ProjectId, null, kind, workspace.Folder, target, expected, input)),
            readProposal: (id, proposal) => queue.List(id).Single(item => item.Id == proposal));
        await reviewRunner.RunAsync(restored, coder.Id, "Stage a new file", () => store.Save(restored), default);
        var staged = queue.List(project).Single();
        await reviewRunner.RunAsync(restored, coder.Id, "", () => store.Save(restored), default);
        Require(restored.Tasks.Last().Status == "Paused" && createReplies.Count == 1 &&
            !File.Exists(Path.Combine(state.Folder, "proposal.txt")), "A pending proposal pauses the role without writing.");
        queue.Start(project, staged.Id);
        await new TeamFolderTools(state.Folder).WriteAsync(staged.Target, staged.Input, default, createOnly: true);
        queue.Finish(project, staged.Id, ProjectToolStatus.Completed, "Created proposal.txt.");
        await reviewRunner.RunAsync(restored, coder.Id, "", () => store.Save(restored), default);
        Require(restored.Tasks.Last().Status == "Completed" && createReplies.Count == 0, "A reviewed proposal can be resumed.");

        var inlineReplies = new Queue<string>([Answer("write", path: "inline.txt", content: "Approved"),
            Answer("finish", "Saw the result.")]);
        var inlineRunId = Guid.NewGuid();
        var pendingReview = new TaskCompletionSource<ProjectToolProposal>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approve = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inlineRunner = new TeamWorkspaceRunner((_, _, prompt, _) =>
        {
            if (inlineReplies.Count == 1)
                Require(prompt.Contains("Wrote inline.txt", StringComparison.Ordinal), "The role receives the actual effect result in the same run.");
            return Task.FromResult(inlineReplies.Dequeue());
        }, proposeEffect: (workspace, kind, target, expected, input) =>
            Task.FromResult(queue.Enqueue(workspace.ProjectId, null, kind, workspace.Folder, target, expected, input,
                teamRunId: inlineRunId)),
            reviewEffect: async (_, proposal, token) =>
            {
                pendingReview.SetResult(proposal);
                await approve.Task.WaitAsync(token);
                queue.Start(project, proposal.Id);
                var result = await new TeamFolderTools(state.Folder).WriteAsync(proposal.Target, proposal.Input, token, createOnly: true);
                return queue.Finish(project, proposal.Id, ProjectToolStatus.Completed, result);
            });
        var inline = inlineRunner.RunAsync(restored, coder.Id, "Create a file after approval", () => store.Save(restored), default);
        var pending = await pendingReview.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(queue.List(project).First().Id == pending.Id && !File.Exists(Path.Combine(state.Folder, "inline.txt")) &&
            !inline.IsCompleted, "The live team run waits for a decision before writing.");
        approve.SetResult();
        await inline;
        Require(restored.Tasks.Last().Status == "Completed" && inlineReplies.Count == 0,
            "An inline approval continues the current run without a second Resume click.");

        Console.WriteLine("Team workspace delegation, ordering, reviewed effects, role grants, persistence and stop/resume passed.");
    }

    private static string Answer(string action, string message = "", string path = "", string content = "", object[]? assignments = null) =>
        JsonSerializer.Serialize(new { action, message, path, content, recipient = "", assignments = assignments ?? [] });

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
