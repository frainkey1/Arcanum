using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal sealed partial class TeamWorkspaceView : UserControl
{
    private readonly Func<IReadOnlyList<TeamModelChoice>> models;
    private readonly Action<TeamState> save;
    private readonly Func<IReadOnlyList<TeamRole>> templates;
    private readonly Action<TeamRole> saveTemplate;
    private readonly Func<TeamState, Guid?, string, IProgress<TeamState>, CancellationToken, Task> run;
    private readonly Func<IReadOnlyList<TeamState>>? teamPresets;
    private readonly Func<string>? defaultFolder;
    private readonly Action? deleteProject;
    private TeamState state;
    private CancellationTokenSource? currentCancellation;
    private Task operation = Task.CompletedTask;
    private TaskCompletionSource<ScopedToolDecision>? pendingToolApproval;
    private bool refreshing;
    private bool closing;
    private Guid? editingRole;
    private Guid? editingTask;
    private int activityCount = -1;

    internal TeamWorkspaceView(TeamState state, Func<IReadOnlyList<TeamModelChoice>> models,
        Action<TeamState> save, Func<IReadOnlyList<TeamRole>> templates, Action<TeamRole> saveTemplate,
        Func<TeamState, Guid?, string, IProgress<TeamState>, CancellationToken, Task> run,
        Func<IReadOnlyList<TeamState>>? teamPresets = null, Func<string>? defaultFolder = null, Action? deleteProject = null)
    {
        this.state = state;
        this.models = models;
        this.save = save;
        this.templates = templates;
        this.saveTemplate = saveTemplate;
        this.run = run;
        this.teamPresets = teamPresets;
        this.defaultFolder = defaultFolder;
        this.deleteProject = deleteProject;
        InitializeComponent();
        CopyTeamButton.Visibility = teamPresets is null ? Visibility.Collapsed : Visibility.Visible;
        DeleteProjectButton.Visibility = deleteProject is null ? Visibility.Collapsed : Visibility.Visible;
        ShowSavedCommand();
        RefreshViews();
        ApplyPaneLayout();
    }

    internal Guid ProjectId => state.ProjectId;
    internal bool IsBusy => currentCancellation is not null;

    private void DeleteProject_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit)
            deleteProject?.Invoke();
    }

    private bool CanEdit => currentCancellation is null && !closing;

    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyPaneLayout();

    private void CompactPane_Changed(object sender, SelectionChangedEventArgs e) => ApplyPaneLayout();

    private void ApplyPaneLayout()
    {
        if (WorkPanel is null)
            return;

        var compact = ActualWidth < 790;
        CompactPane.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        var selectedPane = CompactPane.SelectedIndex;
        SetPane(TeamPanel, TeamColumn, !compact || selectedPane == 0, 2.2);
        SetPane(ConversationPanel, ChatColumn, !compact || selectedPane == 1, 4.6);
        SetPane(WorkPanel, WorkColumn, !compact || selectedPane == 2, 2.9);
        FirstGap.Width = SecondGap.Width = new GridLength(compact ? 0 : 8);
    }

    private static void SetPane(FrameworkElement pane, ColumnDefinition column, bool visible, double proportion)
    {
        pane.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        column.Width = visible ? new GridLength(proportion, GridUnitType.Star) : new GridLength(0);
    }

    private void RefreshViews()
    {
        refreshing = true;
        try
        {
            ProjectHeading.Text = state.ProjectName;
            FolderSummary.Text = $"{state.Method}   ·   {state.Folder}";
            FolderSummary.ToolTip = state.Folder;
            AllowFolderWrites.IsChecked = state.FolderAuthorized;
            DefaultFolderButton.Visibility = defaultFolder is null || state.Method == "Team folder"
                ? Visibility.Collapsed : Visibility.Visible;
            CommandStatus.Text = state.CommandAuthorized
                ? $"Approved: {state.CommandPath}"
                : "No build or test command approved.";
            ObjectiveText.Text = string.IsNullOrWhiteSpace(state.Objective)
                ? state.Roles.Count == 0 ? "Add a team member and choose a local model to start." : "Set a project objective or message a role."
                : state.Objective;

            var selectedRole = Roster.SelectedValue;
            Roster.ItemsSource = state.Roles.Select(role => new RosterItem(role.Id, role.Name,
                string.IsNullOrWhiteSpace(role.ModelPath) ? "Choose a model" : Path.GetFileNameWithoutExtension(role.ModelPath),
                DescribeRole(role))).ToArray();
            Roster.SelectedValue = selectedRole;

            var recipientId = (Recipient.SelectedItem as RecipientItem)?.Id;
            var recipients = new List<RecipientItem> { new(null, "Team / Supervisor") };
            recipients.AddRange(state.Roles.Select(role => new RecipientItem(role.Id, role.Name)));
            Recipient.ItemsSource = recipients;
            Recipient.SelectedItem = recipients.FirstOrDefault(choice => choice.Id == recipientId) ?? recipients[0];

            var selectedTask = Tasks.SelectedValue;
            Tasks.ItemsSource = state.Tasks.Select(task => new TaskItem(task.Id, task.Title, DescribeTask(task), task.Result)).ToArray();
            Tasks.SelectedValue = selectedTask;
            var conversation = state.Activity.TakeLast(200).ToArray();
            Conversation.ItemsSource = conversation;
            if (activityCount != state.Activity.Count && conversation.Length > 0)
                Conversation.ScrollIntoView(conversation[^1]);
            activityCount = state.Activity.Count;
            Decisions.ItemsSource = state.Activity.Where(item => item.Kind == "Decision").Reverse().ToArray();
            Checks.ItemsSource = state.Activity.Where(item => item.Kind == "Check").Reverse().ToArray();
        }
        finally
        {
            refreshing = false;
        }
        RefreshButtons();
    }

    private string DescribeRole(TeamRole role)
    {
        var labels = new List<string>();
        if (state.SupervisorId == role.Id)
            labels.Add("Supervisor");
        if (state.Tasks.Any(task => task.RoleId == role.Id && task.Status.Equals("Running", StringComparison.OrdinalIgnoreCase)))
            labels.Add("Working");
        if (role.CanWrite && state.FolderAuthorized)
            labels.Add("Edit files");
        if (role.CanRun && state.CommandAuthorized)
            labels.Add("Run checks");
        return string.Join(" · ", labels);
    }

    private string DescribeTask(TeamTask task)
    {
        var role = state.Roles.Find(item => item.Id == task.RoleId)?.Name ?? "Unassigned";
        var result = $"{task.Status} · {role}";
        if (task.DependsOn.Count == 0)
            return result;
        var prerequisites = state.Tasks.Where(item => task.DependsOn.Contains(item.Id)).Select(item => item.Title);
        return $"{result}\nAfter {string.Join(", ", prerequisites)}";
    }

    private void RefreshButtons()
    {
        var canEdit = CanEdit;
        FolderControls.IsEnabled = TeamActions.IsEnabled = ManageRoles.IsEnabled = ComposerPanel.IsEnabled = canEdit;
        TaskActions.IsEnabled = TaskEditor.IsEnabled = DecisionEntry.IsEnabled = canEdit;
        StopButton.Visibility = currentCancellation is null ? Visibility.Collapsed : Visibility.Visible;
        StopButton.IsEnabled = currentCancellation?.IsCancellationRequested == false;
        SendButton.IsEnabled = state.Roles.Count > 0;
        ResumeButton.IsEnabled = state.Roles.Count > 0 && state.Tasks.Any(task => task.Status.Equals("Queued", StringComparison.OrdinalIgnoreCase) ||
            task.Status.Equals("Paused", StringComparison.OrdinalIgnoreCase));
    }

    private void SetStatus(string message) => StatusText.Text = message;

    internal async Task<ScopedToolDecision> ReviewToolAsync(TeamRole role, ProjectToolProposal proposal, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var approval = new TaskCompletionSource<ScopedToolDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingToolApproval = approval;
        ToolApprovalHeading.Text = $"{role.Name} requests approval";
        ToolApprovalDetails.Text = ProjectToolsView.Format(proposal);
        ToolApprovalCard.Visibility = Visibility.Visible;
        TeamApproveOnce.Focus();
        try
        {
            return await approval.Task.WaitAsync(token);
        }
        finally
        {
            ToolApprovalCard.Visibility = Visibility.Collapsed;
            ToolApprovalDetails.Clear();
            pendingToolApproval = null;
        }
    }

    private void ApproveTeamToolOnce_Click(object sender, RoutedEventArgs e) =>
        pendingToolApproval?.TrySetResult(ScopedToolDecision.ApproveOnce);

    private void ApproveTeamToolForRun_Click(object sender, RoutedEventArgs e) =>
        pendingToolApproval?.TrySetResult(ScopedToolDecision.ApproveForScope);

    private void DenyTeamTool_Click(object sender, RoutedEventArgs e) =>
        pendingToolApproval?.TrySetResult(ScopedToolDecision.Deny);

    private void SaveAndRefresh(string message)
    {
        RefreshViews();
        try
        {
            save(state);
            SetStatus(message);
        }
        catch (Exception error)
        {
            SetStatus($"Could not save the workspace. {error.Message}");
        }
    }

    private string? ChooseFolder(string title, string initialDirectory)
    {
        var dialog = new OpenFolderDialog { Title = title, InitialDirectory = initialDirectory };
        var owner = Window.GetWindow(this);
        return (owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true ? dialog.FolderName : null;
    }

    private void DefaultFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || defaultFolder is null)
            return;
        try
        {
            ChangeFolder(defaultFolder(), "Team folder");
        }
        catch (Exception error)
        {
            SetStatus($"Could not open the team folder. {error.Message}");
        }
    }

    private void AttachFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var selected = ChooseFolder("Open a local project folder", state.Folder);
        if (selected is null)
            return;
        try
        {
            ChangeFolder(Path.GetFullPath(selected), "Direct folder");
        }
        catch (Exception error)
        {
            SetStatus(error.Message);
        }
    }

    private async void Worktree_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var source = ChooseFolder("Choose the Git repository", state.Folder);
        if (source is null)
            return;
        var destinationParent = ChooseFolder("Choose where to create the worktree folder", source);
        if (destinationParent is null)
            return;

        await StartOperationAsync(async token =>
        {
            var repositoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
            var destination = Path.Combine(destinationParent, $"{repositoryName}-team-{Guid.NewGuid():N}");
            SetStatus("Creating Git worktree…");
            destination = await TeamFolderTools.CreateWorktreeAsync(source, destination, token);
            ChangeFolder(destination, "Git worktree");
        });
    }

    private void ChangeFolder(string folder, string method)
    {
        if (!string.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(state.Folder),
                StringComparison.OrdinalIgnoreCase))
        {
            state.Folder = folder;
            state.FolderAuthorized = method == "Team folder";
            state.CommandAuthorized = false;
            state.CommandPath = string.Empty;
            state.CommandArguments = string.Empty;
            FilePreview.Clear();
            ProjectFiles.ItemsSource = null;
            ShowSavedCommand();
        }
        state.Method = method;
        SaveAndRefresh("Project folder connected.");
        if (WorkTabs.SelectedIndex == 1)
            RefreshFiles();
    }

    private void Explorer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(state.Folder) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            SetStatus($"Could not open the project folder. {error.Message}");
        }
    }

    private void FolderPermission_Changed(object sender, RoutedEventArgs e)
    {
        if (refreshing || !CanEdit)
            return;
        state.FolderAuthorized = AllowFolderWrites.IsChecked == true;
        SaveAndRefresh(state.FolderAuthorized ? "Roles with edit permission may write to this folder." : "Folder write permission revoked.");
    }

    private void ShowSavedCommand()
    {
        CommandPathInput.Text = state.CommandPath;
        CommandArgumentsInput.Text = state.CommandArguments;
    }

    private void SelectExecutable_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var dialog = new OpenFileDialog { Title = "Choose a build or test executable", Filter = "Executables (*.exe)|*.exe" };
        var owner = Window.GetWindow(this);
        if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
            CommandPathInput.Text = dialog.FileName;
    }

    private void ApproveCommand_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var path = CommandPathInput.Text.Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus("Choose an existing executable (.exe) using its full path.");
            return;
        }

        state.CommandPath = Path.GetFullPath(path);
        state.CommandArguments = CommandArgumentsInput.Text.Replace("\r\n", "\n").Replace('\r', '\n');
        state.CommandAuthorized = true;
        SaveAndRefresh("Build or test command approved for this folder.");
    }

    private void RevokeCommand_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        state.CommandAuthorized = false;
        SaveAndRefresh("Build or test command access revoked.");
    }

    private TeamRole? SelectedRole() => Roster.SelectedValue is Guid id ? state.Roles.Find(role => role.Id == id) : null;

    private void ManageRole_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var selected = SelectedRole();
        if (selected is null)
        {
            SetStatus("Select a team member to edit its role.");
            return;
        }
        OpenRoleEditor(selected, false);
    }

    private void AddMember_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit)
            OpenRoleEditor(null, false);
    }

    private void NewRole_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit)
            OpenRoleEditor(null, true);
    }

    private void OpenRoleEditor(TeamRole? role, bool saveForReuse)
    {
        TeamPresetEditor.Visibility = Visibility.Collapsed;
        editingRole = role?.Id;
        RoleEditorHeading.Text = role is not null ? "Edit member" : saveForReuse ? "Create reusable role" : "Add team member";
        RoleTemplates.ItemsSource = templates();
        RoleTemplates.SelectedIndex = -1;
        ApplyRole(role);
        RoleSupervisor.IsChecked = role is not null && state.SupervisorId == role.Id;
        SaveRoleTemplate.IsChecked = saveForReuse;
        RemoveRoleButton.Visibility = role is null ? Visibility.Collapsed : Visibility.Visible;
        RoleEditor.Visibility = Visibility.Visible;
        RoleName.Focus();
    }

    private void ApplyRole(TeamRole? role)
    {
        var choices = models().ToList();
        if (role is not null && !string.IsNullOrWhiteSpace(role.ModelPath) &&
            !choices.Any(model => string.Equals(model.Path, role.ModelPath, StringComparison.OrdinalIgnoreCase)))
        {
            choices.Add(new TeamModelChoice(role.ModelPath, Path.GetFileNameWithoutExtension(role.ModelPath)));
        }
        RoleModel.ItemsSource = choices;
        RoleModel.SelectedValue = role?.ModelPath;
        RoleName.Text = role?.Name ?? string.Empty;
        RoleInstructions.Text = role?.Instructions ?? string.Empty;
        RoleCanWrite.IsChecked = role?.CanWrite == true;
        RoleCanRun.IsChecked = role?.CanRun == true;
    }

    private void RoleTemplate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (CanEdit && RoleTemplates.SelectedItem is TeamRole template)
            ApplyRole(template);
    }

    private void SaveRole_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var name = RoleName.Text.Trim();
        if (name.Length == 0 || RoleModel.SelectedItem is not TeamModelChoice model)
        {
            SetStatus("Enter a role name and select a local model.");
            return;
        }
        if (state.Roles.Any(role => role.Id != editingRole && string.Equals(role.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus("Choose a role name that is unique within this team.");
            return;
        }

        var role = new TeamRole(editingRole ?? Guid.NewGuid(), name, model.Path, RoleInstructions.Text.Trim(),
            RoleCanWrite.IsChecked == true, RoleCanRun.IsChecked == true);
        if (SaveRoleTemplate.IsChecked == true)
        {
            try
            {
                var saved = templates().FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                saveTemplate(role with { Id = saved?.Id ?? role.Id });
            }
            catch (Exception error)
            {
                SetStatus($"Could not save the reusable role. {error.Message}");
                return;
            }
        }

        var index = state.Roles.FindIndex(item => item.Id == role.Id);
        if (index < 0)
            state.Roles.Add(role);
        else
            state.Roles[index] = role;
        if (RoleSupervisor.IsChecked == true)
            state.SupervisorId = role.Id;
        else if (state.SupervisorId == role.Id)
            state.SupervisorId = null;

        CancelRole_Click(sender, e);
        SaveAndRefresh($"Saved {role.Name}.");
        Roster.SelectedValue = role.Id;
    }

    private void RemoveRole_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || editingRole is not Guid roleId)
            return;
        if (state.Tasks.Any(task => task.RoleId == roleId &&
            !task.Status.Equals("Completed", StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus("Reassign this member’s unfinished tasks before removing the member.");
            return;
        }
        state.Roles.RemoveAll(role => role.Id == roleId);
        if (state.SupervisorId == roleId)
            state.SupervisorId = null;
        CancelRole_Click(sender, e);
        SaveAndRefresh("Team member removed.");
    }

    private void CancelRole_Click(object sender, RoutedEventArgs e)
    {
        editingRole = null;
        RoleEditor.Visibility = Visibility.Collapsed;
    }

    private void CopyTeam_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || teamPresets is null)
            return;
        try
        {
            var choices = teamPresets().Where(project => project.ProjectId != state.ProjectId && project.Roles.Count > 0).ToArray();
            if (choices.Length == 0)
            {
                SetStatus("There are no other project teams with saved roles.");
                return;
            }
            CancelRole_Click(sender, e);
            TeamPresets.ItemsSource = choices;
            TeamPresets.SelectedIndex = 0;
            TeamPresetEditor.Visibility = Visibility.Visible;
        }
        catch (Exception error)
        {
            SetStatus($"Could not load saved teams. {error.Message}");
        }
    }

    private void ImportTeam_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || TeamPresets.SelectedItem is not TeamState preset)
            return;
        var imported = 0;
        foreach (var role in preset.Roles)
        {
            if (state.Roles.Any(item => item.Name.Equals(role.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            var member = role with { Id = Guid.NewGuid(), CanWrite = false, CanRun = false };
            state.Roles.Add(member);
            if (state.SupervisorId is null && preset.SupervisorId == role.Id)
                state.SupervisorId = member.Id;
            imported++;
        }
        CancelTeamCopy_Click(sender, e);
        SaveAndRefresh(imported == 1 ? "Copied 1 role." : $"Copied {imported} roles.");
    }

    private void CancelTeamCopy_Click(object sender, RoutedEventArgs e) => TeamPresetEditor.Visibility = Visibility.Collapsed;

    private void EditObjective_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        ObjectiveInput.Text = state.Objective;
        ObjectiveEditor.Visibility = Visibility.Visible;
        ObjectiveInput.Focus();
    }

    private void SaveObjective_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        state.Objective = ObjectiveInput.Text.Trim();
        CancelObjective_Click(sender, e);
        SaveAndRefresh("Project objective saved.");
    }

    private void CancelObjective_Click(object sender, RoutedEventArgs e) => ObjectiveEditor.Visibility = Visibility.Collapsed;

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var message = TeamComposer.Text.Trim();
        if (message.Length == 0)
        {
            TeamComposer.Focus();
            return;
        }
        var role = (Recipient.SelectedItem as RecipientItem)?.Id;
        await StartRunAsync(role, message);
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit)
            await StartRunAsync(null, string.Empty);
    }

    private Task StartRunAsync(Guid? role, string message) => StartOperationAsync(async token =>
    {
        SetStatus("Running team tasks…");
        var progress = new Progress<TeamState>(updated =>
        {
            if (currentCancellation?.Token == token && !closing)
            {
                state = updated;
                RefreshViews();
            }
        });
        await run(state, role, message, progress, token);
        if (message.Length > 0)
            TeamComposer.Clear();
        SetStatus("Team run finished.");
    });

    private Task StartOperationAsync(Func<CancellationToken, Task> work)
    {
        if (!CanEdit)
            return operation;
        var cancellation = new CancellationTokenSource();
        currentCancellation = cancellation;
        RefreshButtons();
        operation = RunOperationAsync(work, cancellation);
        return operation;
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> work, CancellationTokenSource cancellation)
    {
        try
        {
            await work(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetStatus("Stopped.");
        }
        catch (Exception error)
        {
            SetStatus(error.Message);
        }
        finally
        {
            currentCancellation = null;
            cancellation.Dispose();
            RefreshViews();
            if (!closing && WorkTabs.SelectedIndex == 1)
                RefreshFiles();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        currentCancellation?.Cancel();
        RefreshButtons();
    }

    internal Task StopAsync()
    {
        closing = true;
        currentCancellation?.Cancel();
        return operation;
    }

    private TeamTask? SelectedTask() => Tasks.SelectedValue is Guid id ? state.Tasks.Find(task => task.Id == id) : null;

    private void AddTask_Click(object sender, RoutedEventArgs e)
    {
        if (CanEdit)
            OpenTaskEditor(null);
    }

    private void EditTask_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var task = SelectedTask();
        if (task is null)
        {
            SetStatus("Select a task to edit.");
            return;
        }
        OpenTaskEditor(task);
    }

    private void OpenTaskEditor(TeamTask? task)
    {
        editingTask = task?.Id;
        TaskTitleInput.Text = task?.Title ?? string.Empty;
        TaskBrief.Text = task?.Brief ?? string.Empty;
        TaskRole.ItemsSource = state.Roles.ToArray();
        TaskRole.SelectedValue = task?.RoleId;
        TaskEditor.Visibility = Visibility.Visible;
        TaskTitleInput.Focus();
    }

    private void SaveTask_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var title = TaskTitleInput.Text.Trim();
        if (title.Length == 0 || TaskRole.SelectedItem is not TeamRole role)
        {
            SetStatus("Enter a task title and select its assigned role.");
            return;
        }
        var task = state.Tasks.Find(item => item.Id == editingTask);
        if (task is null)
        {
            task = new TeamTask { Id = Guid.NewGuid(), Status = "Queued", Result = string.Empty };
            state.Tasks.Add(task);
        }
        task.Title = title;
        task.Brief = TaskBrief.Text.Trim();
        task.RoleId = role.Id;
        CancelTask_Click(sender, e);
        SaveAndRefresh("Task saved.");
        Tasks.SelectedValue = task.Id;
    }

    private void RequeueTask_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var task = SelectedTask();
        if (task is null)
        {
            SetStatus("Select a task to requeue.");
            return;
        }
        if (!state.Roles.Any(role => role.Id == task.RoleId))
        {
            SetStatus("Assign this task to a team member before requeuing it.");
            return;
        }
        task.Status = "Queued";
        task.Result = string.Empty;
        SaveAndRefresh("Task queued. Select Resume to run it.");
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        editingTask = null;
        TaskEditor.Visibility = Visibility.Collapsed;
    }

    private void WorkTabs_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, WorkTabs) && WorkTabs.SelectedIndex == 1 && ProjectFiles is not null)
            RefreshFiles();
    }

    private void RefreshFiles_Click(object sender, RoutedEventArgs e) => RefreshFiles();

    private void RefreshFiles()
    {
        if (currentCancellation is not null)
            return;
        try
        {
            var list = new TeamFolderTools(state.Folder).ListFiles();
            var selected = ProjectFiles.SelectedItem as string;
            var paths = list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ProjectFiles.ItemsSource = paths.Where(path => path is not "No project files yet." and not "… File listing truncated.").ToArray();
            if (ProjectFiles.Items.Count == 0 || paths.LastOrDefault() == "… File listing truncated.")
                FilePreview.Text = paths.LastOrDefault() ?? string.Empty;
            ProjectFiles.SelectedItem = selected;
        }
        catch (Exception error)
        {
            SetStatus($"Could not list the project files. {error.Message}");
        }
    }

    private async void PreviewFile_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit || ProjectFiles.SelectedItem is not string path)
            return;
        await StartOperationAsync(async token =>
        {
            FilePreview.Text = await new TeamFolderTools(state.Folder).ReadAsync(path, token);
            SetStatus(path);
        });
    }

    private void RecordDecision_Click(object sender, RoutedEventArgs e)
    {
        if (!CanEdit)
            return;
        var decision = DecisionInput.Text.Trim();
        if (decision.Length == 0)
            return;
        state.Activity.Add(new TeamActivity("Decision", "You", decision, DateTimeOffset.Now));
        DecisionInput.Clear();
        SaveAndRefresh("Decision recorded.");
    }

    private sealed record RecipientItem(Guid? Id, string Name);
    private sealed record RosterItem(Guid Id, string Name, string Model, string Status);
    private sealed record TaskItem(Guid Id, string Title, string Detail, string Result);
}
