using System.IO;
using System.Text;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private TeamWorkspaceStore? teamStore;

    private void ChooseTeamWorkspace(Button anchor, WorkspaceTab? launcher, ChatProject? project = null)
    {
        if (closing)
            return;
        PerformHistoryAction("Open Team Workspace", () =>
        {
            if (project is not null)
            {
                OpenTeamWorkspace(project, launcher);
                return;
            }

            var menu = CreateHistoryMenu(anchor);
            AddMenuAction(menu, "New team project…", () =>
            {
                if (CreateWritingProject() is { } created)
                    OpenTeamWorkspace(created, launcher);
            });
            foreach (var existing in Projects.ListProjects())
                AddMenuAction(menu, existing.Name, () => OpenTeamWorkspace(existing, launcher));
            menu.IsOpen = true;
        });
    }

    private void OpenTeamWorkspace(ChatProject project, WorkspaceTab? launcher)
    {
        if (closing)
            return;
        teamStore ??= new TeamWorkspaceStore(DataDirectory);
        var existing = WorkspaceTabs.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<WorkspaceTab>()
            .FirstOrDefault(tab => tab.Page is TeamWorkspaceView view && view.ProjectId == project.Id);
        workspaceFullView = true;
        if (existing is not null)
        {
            SelectWorkspaceTab(existing);
            return;
        }

        var state = teamStore.Open(project.Id, project.Name);
        TeamWorkspaceView page = null!;
        page = new TeamWorkspaceView(state, ReadTeamModels, teamStore.Save,
            teamStore.GetRoles, teamStore.SaveRole,
            (team, recipient, message, progress, token) => RunTeamAsync(page, team, recipient, message, progress, token),
            () =>
            {
                var projectIds = Projects.ListProjects().Select(item => item.Id).ToHashSet();
                return teamStore.GetTeams().Where(team => projectIds.Contains(team.ProjectId)).ToArray();
            },
            () => Directory.CreateDirectory(teamStore.DefaultFolder(project.Id)).FullName,
            () => ConfirmDeleteProject(project));
        SelectWorkspaceTab(OpenWorkspacePage($"Team · {project.Name}", page, launcher));
    }

    private IReadOnlyList<TeamModelChoice> ReadTeamModels() => CompatibleTextModels()
        .Select(path => new TeamModelChoice(path, ChatModelDisplayName(path))).ToArray();

    private async Task RunTeamAsync(TeamWorkspaceView page, TeamState state, Guid? recipient, string message,
        IProgress<TeamState> progress, CancellationToken cancellationToken)
    {
        if (closing || cancellation is not null || LocalRuntimeBusy || runtimeMaintenanceOpen)
            throw new InvalidOperationException("Wait for the current local job.");

        var restoreModel = ModelReady ? modelPath : null;
        var teamRunId = Guid.NewGuid();
        var approvals = new ProjectToolApprovalScope(state.ProjectId, null, teamRunId);
        var runner = new TeamWorkspaceRunner(ReplyAsTeamRoleAsync, projectPermissions,
            (team, kind, target, expected, input) =>
            {
                var project = Projects.GetProject(team.ProjectId) ?? throw new InvalidOperationException("The project is unavailable.");
                return ProposeProjectToolAsync(project, kind, target, expected, input, teamRunId);
            },
            (projectId, proposalId) => projectTools.List(projectId).FirstOrDefault(item => item.Id == proposalId),
            async (role, proposal, token) =>
            {
                try
                {
                    if (proposal.FullAccess)
                        return await ExecuteProjectToolAsync(proposal, once: false, token);
                    var decision = approvals.Allows(proposal)
                        ? ScopedToolDecision.ApproveOnce
                        : await page.ReviewToolAsync(role, proposal, token);
                    token.ThrowIfCancellationRequested();
                    if (decision == ScopedToolDecision.Deny)
                        return DenyPendingProjectTool(proposal);

                    var result = await ExecuteProjectToolAsync(proposal, once: true, token);
                    if (decision == ScopedToolDecision.ApproveForScope &&
                        result.Status is ProjectToolStatus.Completed or ProjectToolStatus.Failed)
                        approvals.Remember(proposal);
                    return result;
                }
                catch
                {
                    if (projectTools.List(proposal.ProjectId).Any(item => item.Id == proposal.Id && item.Status == ProjectToolStatus.Pending))
                        projectTools.CancelPending(proposal.ProjectId, proposal.Id);
                    throw;
                }
            },
            modelMessageCompleted: () => NotifyModelReply());
        await ExecuteAsync(async token =>
        {
            try
            {
                await runner.RunAsync(state, recipient, message, () =>
                {
                    teamStore!.Save(state);
                    progress.Report(state);
                }, token);
            }
            finally
            {
                if (worker is not null && !ModelReady)
                {
                    await ReleaseWorkerAsync();
                    ModelStatus.Text = modelPath is null ? "Choose a model" : "Model unloaded";
                    if (!closing && !token.IsCancellationRequested && restoreModel is not null)
                        await EnsureWorkerAsync(restoreModel, token);
                }
            }
        }, cancellationToken: cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        if (replyError is { } error)
            throw new InvalidOperationException(error);
    }

    private async Task<string> ReplyAsTeamRoleAsync(TeamRole role, string system, string request, CancellationToken token)
    {
        if (!modelPaths.Contains(role.ModelPath, StringComparer.OrdinalIgnoreCase) || !File.Exists(role.ModelPath))
            throw new InvalidOperationException($"Choose an installed local model for {role.Name}.");
        var engine = await EnsureWorkerAsync(role.ModelPath, token);
        PromptMessage[] prompt = [new(ChatRole.System, system), new(ChatRole.User, request)];
        var available = engine.ContextSize - await engine.CountContextTokensAsync(prompt, token) - 32;
        if (available < 256)
            throw new InvalidOperationException($"The task and tool context are too long for {role.Name}'s model.");
        var response = new StringBuilder();
        try
        {
            await foreach (var chunk in engine.StreamStructuredAsync(prompt, Math.Min(available, 4096), TeamWorkspaceRunner.ResponseSchema, token))
                response.Append(chunk);
        }
        catch (ReplyLimitException)
        {
            throw new InvalidOperationException($"{role.Name}'s response reached the output limit. Try a smaller task.");
        }
        return response.ToString();
    }
}
