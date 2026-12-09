using System.IO;
using Arcanum.LocalServices;

internal static class Pass6PermissionChecks
{
    public static void Run(string scratch)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, $"pass6-{Guid.NewGuid():N}")).FullName;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var store = new ProjectPermissionStore(directory);
        Require(!store.IsFullAccessEnabled);
        Require(!store.CanUseFullAccess(ProjectCapability.Command));
        store.SetFullAccess(true);
        Require(new ProjectPermissionStore(directory).IsFullAccessEnabled);
        Require(store.CanUseFullAccess(ProjectCapability.Command));
        Require(!store.CanUseFullAccess(ProjectCapability.Plugin));
        store.SetEnabled(ProjectCapability.Command, false);
        Require(!store.CanUseFullAccess(ProjectCapability.Command));
        store.SetEnabled(ProjectCapability.Command, true);
        using var fullAccess = store.AuthorizeFullAccess(first, ProjectCapability.Command, "fixture", default);
        Require(store.Grants().Count == 0);
        store.SetFullAccess(false);
        Require(fullAccess.Token.IsCancellationRequested);
        Require(!new ProjectPermissionStore(directory).IsFullAccessEnabled);
        try
        {
            using var deniedFullAccess = store.AuthorizeFullAccess(first, ProjectCapability.Command, "fixture", default);
            throw new InvalidOperationException("Full access must be rejected after it is turned off.");
        }
        catch (UnauthorizedAccessException) { }

        const string scope = "fixture/readme.txt";
        Require(!store.Allows(first, ProjectCapability.FileRead, scope));
        var grant = store.Grant(first, ProjectCapability.FileRead, scope);
        Require(store.Allows(first, ProjectCapability.FileRead, scope));
        Require(!store.Allows(second, ProjectCapability.FileRead, scope));
        Require(!store.Allows(first, ProjectCapability.FileRead, "private.txt"));
        using var lease = store.Authorize(first, ProjectCapability.FileRead, scope, allowOnce: false, default);
        store.Revoke(grant.Id);
        Require(lease.Token.IsCancellationRequested);
        Require(!new ProjectPermissionStore(directory).Allows(first, ProjectCapability.FileRead, scope));

        using var once = store.Authorize(first, ProjectCapability.FileWrite, scope, allowOnce: true, default);
        Require(!store.Allows(first, ProjectCapability.FileWrite, scope));
        store.SetEnabled(ProjectCapability.FileWrite, false);
        Require(once.Token.IsCancellationRequested);
        Require(!new ProjectPermissionStore(directory).IsEnabled(ProjectCapability.FileWrite));

        var queue = new ProjectToolQueue(directory);
        var proposal = queue.Enqueue(first, null, ProjectToolKind.Edit, directory, "a.txt", "original", "replacement");
        Require(queue.Start(first, proposal.Id).Status == ProjectToolStatus.Running);
        var reopened = new ProjectToolQueue(directory);
        reopened.Recover();
        Require(reopened.List(first).Single().Status == ProjectToolStatus.Interrupted);
        Require(reopened.List(second).Count == 0);

        var chat = Guid.NewGuid();
        var command = new ProjectToolProposal(Guid.NewGuid(), first, chat, ProjectToolKind.Command,
            directory, "check.exe", "version-1", "--test", ProjectToolStatus.Pending, "", DateTimeOffset.Now);
        var chatScope = new ProjectToolApprovalScope(first, chat);
        Require(!chatScope.Allows(command));
        chatScope.Remember(command);
        Require(chatScope.Allows(command with { Id = Guid.NewGuid() }));
        Require(!chatScope.Allows(command with { ChatId = Guid.NewGuid() }));
        Require(!chatScope.Allows(command with { ProjectId = second }));
        Require(!chatScope.Allows(command with { Expected = "version-2" }));
        Require(!chatScope.Allows(command with { Input = "--different" }));
        var run = Guid.NewGuid();
        var teamCommand = command with { ChatId = null, TeamRunId = run };
        var teamRun = new ProjectToolApprovalScope(first, null, run);
        teamRun.Remember(teamCommand);
        Require(teamRun.Allows(teamCommand with { Id = Guid.NewGuid() }));
        Require(!new ProjectToolApprovalScope(first, null, Guid.NewGuid()).Allows(teamCommand));
        Require(!chatScope.Allows(teamCommand));
        var abandoned = queue.Enqueue(first, null, ProjectToolKind.Command, directory, "check.exe", teamRunId: run);
        var unrelated = queue.Enqueue(first, chat, ProjectToolKind.List, directory, "");
        reopened.Recover();
        Require(reopened.List(first).Single(item => item.Id == abandoned.Id).Status == ProjectToolStatus.Interrupted);
        Require(reopened.List(first).Single(item => item.Id == unrelated.Id).Status == ProjectToolStatus.Pending);
        Console.WriteLine("Project scope, revocation, global pause, one-time access and tool interruption recovery passed.");
    }

    private static void Require(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("A Pass 6 permission condition failed.");
    }
}
