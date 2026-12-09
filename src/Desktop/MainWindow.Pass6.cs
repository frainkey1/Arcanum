using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;
using Arcanum.ToolHost;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private ProjectPermissionStore projectPermissions = null!;
    private ProjectToolQueue projectTools = null!;
    private McpPluginManager plugins = null!;
    private SkillLibrary skills = null!;
    private readonly Dictionary<ChatWorkspace, SkillLibrary> workspaceSkills = [];
    private ProjectSkillSettings skillSettings = null!;
    private PermissionsView permissionsView = null!;
    private readonly ReplyNotification replyNotification = new();
    private readonly Dictionary<(ChatWorkspace Workspace, Guid? Project), string?> draftSkills = [];

    private sealed record ChatSkill(string Key, SkillLibrary Library, LocalSkill Skill);
    private readonly Dictionary<(Guid Project, Guid Chat), ProjectToolApprovalScope> conversationToolApprovals = [];

    private void InitializePass6()
    {
        projectPermissions = new ProjectPermissionStore(DataDirectory);
        projectTools = new ProjectToolQueue(DataDirectory);
        skillSettings = new ProjectSkillSettings(DataDirectory);
        skills = new SkillLibrary(Path.Combine(DataDirectory, "Skills"));
        plugins = new McpPluginManager(Path.Combine(DataDirectory, "Plugins"), () => projectPermissions.IsEnabled(ProjectCapability.Plugin));
        projectTools.Recover();
        SkillsPanel.Content = new SkillsView(skills);
        foreach (var workspace in Enum.GetValues<ChatWorkspace>())
        {
            var library = new SkillLibrary(Path.Combine(DataDirectory, "WorkspaceSkills", workspace.ToString()), includeStarterSkills: false);
            workspaceSkills.Add(workspace, library);
            modelLibraryView.InitializeWorkspaceSkills(workspace, library, WorkspaceDisplayName(workspace));
        }
        var pluginView = new PluginManagerView(plugins);
        pluginView.OpenPermissionsRequested += () => Permissions_Click(pluginView, new RoutedEventArgs());
        PluginsPanel.Content = pluginView;
        PermissionsPanel.Content = permissionsView = new PermissionsView(projectPermissions,
            id => Projects.GetProject(id)?.Name ?? "Removed project",
            () => (desktopPreferences.ReplyNotificationEnabled, desktopPreferences.ReplyNotificationVolume),
            SaveReplyNotificationSettings);
        Closed += (_, _) => replyNotification.Close();
        developerApiView.ListenerAllowed = () => projectPermissions.IsEnabled(ProjectCapability.LoopbackApi);
        projectPermissions.Changed += (_, _) =>
        {
            if (!projectPermissions.IsEnabled(ProjectCapability.Microphone))
                voiceMedia?.StopCurrentActivity();
            visionMedia?.CancelRevokedCapture();
            if (!projectPermissions.IsEnabled(ProjectCapability.Plugin))
                plugins.CancelRunning();
            if (!projectPermissions.IsEnabled(ProjectCapability.LoopbackApi))
                _ = developerApiView.StopAsync();
        };
    }

    private void Skills_Click(object sender, RoutedEventArgs e) => ShowPage(SkillsPanel);
    private void Plugins_Click(object sender, RoutedEventArgs e) => ShowPage(PluginsPanel);
    private void Permissions_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(PermissionsPanel);
        permissionsView.Refresh();
    }

    private void SaveReplyNotificationSettings(bool enabled, int volume)
    {
        var previous = desktopPreferences;
        desktopPreferences = previous with
        {
            ReplyNotificationEnabled = enabled,
            ReplyNotificationVolume = Math.Clamp(volume, 0, 100)
        };
        if (SavePreferences())
            return;
        desktopPreferences = previous;
        throw new InvalidOperationException("Notification settings could not be saved.");
    }

    private void NotifyModelReply(ReplyStatus status = ReplyStatus.Completed) =>
        replyNotification.PlayIfNeeded(!closing && desktopPreferences.ReplyNotificationEnabled,
            desktopPreferences.ReplyNotificationVolume, status);

    private void ChooseSkill_Click(object sender, RoutedEventArgs e)
    {
        var menu = CreateHistoryMenu(ComposerFilesButton);
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        var chatId = selected?.Id;
        var selectedSkill = ResolveChatSkill();
        AddMenuAction(menu, "Use no skill", () => SetChatSkill(chatId, null), isChecked: selectedSkill is null);
        foreach (var option in AvailableChatSkills())
            AddMenuAction(menu, SkillMenuLabel(option), () => SetChatSkill(chatId, option.Key),
                isChecked: option.Key == selectedSkill?.Key);
        if (chatId is { } id)
            AddMenuAction(menu, "View chat skill usage…", () =>
            {
                var rows = skillSettings.ReadUses(id).Take(12).Select(item => $"{item.When:g} · {item.Name} · {item.Version}");
                var usage = string.Join("\n", rows);
                MessagePrompt.Show(this, usage.Length == 0 ? "No skills have been used in this chat." : usage, "Skill usage");
            });
        AddMenuAction(menu, "Manage general skills…", () => ShowPage(SkillsPanel));
        menu.IsOpen = true;
    }

    private string? EffectiveChatModelPath
    {
        get
        {
            if (IsTemporaryChat || chatWorkspace != ChatWorkspace.Chat)
                return PrimaryWorkspaceModel;
            var project = skillSettings is null ? null : EffectiveProject();
            var model = project is null ? null : skillSettings!.GetProjectModel(project.Id);
            return ModelLibrary.CanAssignTextModel(model) ? model : modelPath;
        }
    }

    private void RefreshChatModelLabel()
    {
        var effective = EffectiveChatModelPath;
        var isProjectModel = chatWorkspace == ChatWorkspace.Chat && effective is not null && EffectiveProject() is { } project &&
            string.Equals(skillSettings.GetProjectModel(project.Id), effective, StringComparison.OrdinalIgnoreCase);
        ModelPickerLabel.Text = effective is null ? "Choose model" : ChatModelDisplayName(effective);
        ModelPickerButton.ToolTip = isProjectModel ? $"{Path.GetFileName(effective)} · Project model"
            : effective is null ? "Choose local model" : $"{Path.GetFileName(effective)} · Default model";
    }

    private void ChooseProjectModel(ChatProject project)
    {
        var menu = CreateHistoryMenu(ProjectPickerButton);
        var current = skillSettings.GetProjectModel(project.Id);
        AddMenuAction(menu, "Use app default", () =>
        {
            skillSettings.SetProjectModel(project.Id, null);
            RefreshChatModelLabel();
            RefreshControls();
        }, isChecked: current is null);
        foreach (var path in CompatibleTextModels())
            AddMenuAction(menu, ChatModelDisplayName(path), () =>
            {
                skillSettings.SetProjectModel(project.Id, path);
                RefreshChatModelLabel();
                RefreshControls();
            }, isChecked: string.Equals(current, path, StringComparison.OrdinalIgnoreCase));
        AddMenuAction(menu, "Open model folder", () => modelLibraryView.OpenAssignedModelFolder(current ?? PrimaryWorkspaceModel));
        menu.IsOpen = true;
    }

    private void ChooseDefaultSkill(ChatProject project)
    {
        var menu = CreateHistoryMenu(ProjectPickerButton);
        var workspace = chatWorkspace;
        var current = ResolveAvailableSkill(skillSettings.GetSelection(null, project.Id, workspace));
        AddMenuAction(menu, "No project default", () => skillSettings.SetProject(project.Id, null, workspace), isChecked: current is null);
        foreach (var option in AvailableChatSkills())
            AddMenuAction(menu, SkillMenuLabel(option), () => skillSettings.SetProject(project.Id, option.Key, workspace),
                isChecked: current?.Key == option.Key);
        menu.IsOpen = true;
    }

    private void SetChatSkill(Guid? chat, string? skillId)
    {
        if (chat is { } id)
            skillSettings.SetChat(id, skillId);
        else
            draftSkills[(chatWorkspace, projectFilter?.Id)] = skillId;
        ChatStatus.Text = ResolveAvailableSkill(skillId) is { Skill: var skill }
            ? $"Skill selected · {skill.Name} · {skill.Version}"
            : "Skill cleared.";
        ScheduleContextUpdate();
    }

    private IEnumerable<ChatSkill> AvailableChatSkills()
    {
        var scoped = workspaceSkills[chatWorkspace];
        return skills.GetSkills().Where(skill => skill.IsEnabled).Select(skill => new ChatSkill(skill.Id, skills, skill))
            .Concat(scoped.GetSkills().Where(skill => skill.IsEnabled)
                .Select(skill => new ChatSkill($"{chatWorkspace}:{skill.Id}", scoped, skill)));
    }

    private string SkillMenuLabel(ChatSkill option)
    {
        var scope = option.Library == skills ? "General" : WorkspaceDisplayName(chatWorkspace);
        return $"{option.Skill.Name} · {option.Skill.Version} · {scope}";
    }

    private ChatSkill? ResolveAvailableSkill(string? key)
    {
        if (key is null)
            return null;
        var colon = key.IndexOf(':');
        if (colon < 0)
            return skills.ResolveEnabled(key) is { } general ? new ChatSkill(key, skills, general) : null;

        if (!key.StartsWith($"{chatWorkspace}:", StringComparison.Ordinal))
            return null;
        var scoped = workspaceSkills[chatWorkspace];
        return scoped.ResolveEnabled(key[(colon + 1)..]) is { } local ? new ChatSkill(key, scoped, local) : null;
    }

    private ChatSkill? ResolveChatSkill()
    {
        if (skills is null || IsTemporaryChat)
            return null;
        return ResolveAvailableSkill(selected is null && draftSkills.TryGetValue((chatWorkspace, projectFilter?.Id), out var choice)
            ? choice
            : skillSettings.GetSelection(selected?.Id, EffectiveProject()?.Id, chatWorkspace));
    }

    private void ApplyNewChatSkill(Guid id)
    {
        if (draftSkills.Remove((chatWorkspace, projectFilter?.Id), out var choice))
            skillSettings.SetChat(id, choice);
    }

    private static string? IncludeSkill(string? instructions, ChatSkill? option)
    {
        if (option is null)
            return instructions;
        var text = option.Library.GetChatInstructions(option.Skill);
        return text.Length == 0 ? instructions : $"{instructions}\n\nLocal skill · {option.Skill.Name} · {option.Skill.Version}\n{text}";
    }

    private void ProjectTools_Click(object sender, RoutedEventArgs e)
    {
        if (closing)
            return;
        if (IsTemporaryChat)
        {
            ChatStatus.Text = "Exit temporary chat to use project tools.";
            return;
        }
        PerformHistoryAction("Open project tools", () =>
        {
            if (EffectiveProject() is { } project)
            {
                OpenProjectTools(project);
                return;
            }

            var menu = CreateHistoryMenu(ComposerFilesButton);
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
            foreach (var available in Projects.ListProjects())
                AddMenuAction(menu, available.Name, () =>
                {
                    if (SelectProject(available))
                        OpenProjectTools(available);
                });
            AddMenuAction(menu, "New project…", () => CreateProject(created => OpenProjectTools(created)));
            menu.IsOpen = true;
        });
    }

    private ProjectToolsView OpenProjectTools(ChatProject project)
    {
        var tab = WorkspaceTabs.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<WorkspaceTab>()
            .FirstOrDefault(tab => tab.Page is ProjectToolsView tools && tools.ProjectId == project.Id);
        if (tab is null)
        {
            var view = new ProjectToolsView(project.Id, project.Name, projectTools, projectPermissions,
                (kind, target, expected, input) => ProposeProjectToolAsync(project, kind, target, expected, input),
                RunProjectToolAsync, ApproveConversationToolAsync, TryRunWithoutPromptAsync,
                DenyProjectTool, token => DiscoverPluginToolsAsync(project.Id, token),
                anchor => ChooseProjectPluginAccess(project, anchor));
            tab = AddWorkspaceTab($"Tools · {project.Name}", view);
        }
        workspaceFullView = true;
        SelectWorkspaceTab(tab);
        return (ProjectToolsView)tab.Page;
    }

    private string ProjectFolder(ChatProject project)
    {
        teamStore ??= new TeamWorkspaceStore(DataDirectory);
        return teamStore.Open(project.Id, project.Name).Folder;
    }

    private async Task<ProjectToolProposal> ProposeProjectToolAsync(ChatProject project, ProjectToolKind kind,
        string target, string expected, string input, Guid? teamRunId = null, bool inline = false)
    {
        if (closing || Projects.GetProject(project.Id) is null)
            throw new InvalidOperationException("The project is unavailable.");
        if (!inline && teamRunId is null && cancellation is not null)
            throw new InvalidOperationException("Wait for the current local job before proposing a tool.");
        var folder = ProjectFolder(project);
        var fullAccess = !inline && projectPermissions.CanUseFullAccess(ProjectToolProposal.CapabilityFor(kind));
        string? baseRevision = null;
        if (kind is ProjectToolKind.Read or ProjectToolKind.Search or ProjectToolKind.Edit or ProjectToolKind.Create && string.IsNullOrWhiteSpace(target))
            throw new ArgumentException("Enter a file path or search text.");
        if (kind == ProjectToolKind.Edit)
        {
            if (expected.Length == 0)
                throw new ArgumentException("Supply the existing text to replace.");
            if (!projectPermissions.IsEnabled(ProjectCapability.FileRead))
                throw new UnauthorizedAccessException("Project file reads are paused in Permissions.");
            using var readLease = fullAccess
                ? projectPermissions.AuthorizeFullAccess(project.Id, ProjectCapability.FileRead, target, default)
                : null;
            var file = new TeamFolderTools(folder).FileTarget(target, fullAccess);
            var contents = await file.Folder.ReadAsync(file.RelativePath, readLease?.Token ?? default);
            if (!contents.ReplaceLineEndings("\n").Contains(expected.ReplaceLineEndings("\n"), StringComparison.Ordinal))
                throw new IOException("The original text does not match the selected project file.");
            baseRevision = TeamFolderTools.TextRevision(contents);
        }
        if (kind == ProjectToolKind.Command)
        {
            if (!Path.IsPathFullyQualified(target) || Path.GetPathRoot(target) is not { Length: 3 } ||
                !Path.GetExtension(target).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose a local standalone Windows executable.");
            expected = fullAccess
                ? await HashProjectExecutableAsync(target, default)
                : Convert.ToHexString(SHA256.HashData(await ReadExecutableAsync(target, default)));
        }

        if (kind == ProjectToolKind.Plugin)
        {
            var plugin = plugins.List().FirstOrDefault(item => item.Enabled && item.Id == target)
                ?? throw new InvalidOperationException("Select an enabled plugin ID.");
            if (!projectPermissions.Allows(project.Id, ProjectCapability.Plugin, PluginScope(plugin)))
                throw new UnauthorizedAccessException("Enable this plugin for this project before proposing calls.");
            var name = expected.Trim();
            if (name.Length == 0)
                throw new ArgumentException("Enter a plugin tool name.");
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(input) ? "{}" : input);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Enter plugin arguments as a JSON object.");
            expected = plugin.Revision;
            input = JsonSerializer.Serialize(new { Name = name, Arguments = document.RootElement });
        }

        Guid? chatId = teamRunId is null && selected is { } chatItem && Projects.GetConversationProject(chatItem.Id)?.Id == project.Id
            ? chatItem.Id : null;
        if (teamRunId is null && chatId is null && EffectiveProject()?.Id == project.Id && selected is null && cancellation is null && FlushDraft())
        {
            selected = store.CreateConversation(project.Id, chatWorkspace);
            chatId = selected.Id;
            ApplyNewChatSkill(selected.Id);
            FlushDraft();
        }
        var proposal = projectTools.Enqueue(project.Id, chatId, kind, folder, target, expected, input, baseRevision, teamRunId, fullAccess);
        if (!inline)
            PublishProjectTool(proposal, fullAccess ? $"Queued {kind} using Full access."
            : $"Pending approval for {kind}. Open Project tools to review the exact target and input.");
        return proposal;
    }

    private void DenyProjectTool(ProjectToolProposal proposal)
    {
        if (cancellation is not null)
            throw new InvalidOperationException("Wait for the current chat reply before denying a tool.");
        DenyPendingProjectTool(proposal);
    }

    private ProjectToolProposal DenyPendingProjectTool(ProjectToolProposal proposal)
    {
        var denied = projectTools.Deny(proposal.ProjectId, proposal.Id);
        projectPermissions.RecordDenial(proposal.ProjectId, proposal.Capability);
        PublishProjectTool(denied, denied.Result);
        return denied;
    }

    private async Task ApproveConversationToolAsync(ProjectToolProposal proposal, CancellationToken token)
    {
        if (proposal.ChatId is not { } chat || Projects.GetConversationProject(chat)?.Id != proposal.ProjectId)
            throw new InvalidOperationException("The proposal's chat is no longer in this project.");
        var completed = await RunProjectToolWithStatusAsync(proposal, once: true, token);
        if (completed?.Status is ProjectToolStatus.Completed or ProjectToolStatus.Failed && !token.IsCancellationRequested)
        {
            var key = (proposal.ProjectId, chat);
            if (!conversationToolApprovals.TryGetValue(key, out var scope))
                conversationToolApprovals[key] = scope = new ProjectToolApprovalScope(proposal.ProjectId, chat);
            scope.Remember(proposal);
        }
    }

    private async Task<bool> TryRunWithoutPromptAsync(ProjectToolProposal proposal, CancellationToken token)
    {
        if (proposal.FullAccess)
        {
            await RunProjectToolAsync(proposal, once: false, token);
            return true;
        }
        if (proposal.ChatId is not { } chat || Projects.GetConversationProject(chat)?.Id != proposal.ProjectId ||
            !conversationToolApprovals.TryGetValue((proposal.ProjectId, chat), out var scope) || !scope.Allows(proposal))
            return false;
        await RunProjectToolAsync(proposal, once: true, token);
        return true;
    }

    private async Task RunProjectToolAsync(ProjectToolProposal proposal, bool once, CancellationToken token) =>
        await RunProjectToolWithStatusAsync(proposal, once, token);

    private async Task<ProjectToolProposal?> RunProjectToolWithStatusAsync(
        ProjectToolProposal proposal, bool once, CancellationToken token)
    {
        if (closing || cancellation is not null || LocalRuntimeBusy)
            throw new InvalidOperationException("Wait for the current local job.");
        if (proposal.TeamRunId is not null)
            throw new InvalidOperationException("Review this proposal in Team Workspace.");
        ProjectToolProposal? completed = null;
        await ExecuteAsync(async activeToken => completed = await ExecuteProjectToolAsync(proposal, once, activeToken),
            cancellationToken: token);
        if (replyError is { } failure)
            throw new InvalidOperationException(failure);
        return completed;
    }

    private async Task<ProjectToolProposal> ExecuteProjectToolAsync(ProjectToolProposal proposal, bool once, CancellationToken token,
        bool inline = false)
    {
        var project = Projects.GetProject(proposal.ProjectId)
            ?? throw new InvalidOperationException("The project is unavailable.");
        if (!string.Equals(ProjectFolder(project), proposal.Folder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The project folder changed. Create a new proposal.");

        using var lease = proposal.FullAccess
            ? projectPermissions.AuthorizeFullAccess(project.Id, proposal.Capability, proposal.Resource, token)
            : projectPermissions.Authorize(project.Id, proposal.Capability, proposal.Resource, once, token);
        lease.Token.ThrowIfCancellationRequested();
        projectTools.Start(project.Id, proposal.Id);
        ProjectToolStatus status;
        string result;
        try
        {
            result = await RunProjectEffectAsync(proposal, lease.Token);
            status = ProjectToolStatus.Completed;
        }
        catch (OperationCanceledException)
        {
            status = ProjectToolStatus.Interrupted;
            result = "Stopped or revoked. Review any effects before proposing this action again.";
        }
        catch (Exception error)
        {
            status = ProjectToolStatus.Failed;
            result = error.Message;
        }
        var item = projectTools.Finish(project.Id, proposal.Id, status, result);
        if (!inline)
            PublishProjectTool(item, item.Result);
        return item;
    }

    private async Task<string> RunProjectEffectAsync(ProjectToolProposal item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = new TeamFolderTools(item.Folder);
        switch (item.Kind)
        {
            case ProjectToolKind.List:
                return folder.ListFiles();
            case ProjectToolKind.Read:
                var read = folder.FileTarget(item.Target, item.FullAccess);
                return await read.Folder.ReadAsync(read.RelativePath, token);
            case ProjectToolKind.Search:
                var lines = folder.ListFiles().Split('\n').Select(line => line.TrimEnd('\r'))
                    .Where(line => line.Contains(item.Target, StringComparison.OrdinalIgnoreCase)).ToArray();
                return lines.Length == 0 ? "No matching files." : string.Join("\n", lines);
            case ProjectToolKind.Edit:
                var edit = folder.FileTarget(item.Target, item.FullAccess);
                return await edit.Folder.ReplaceAsync(edit.RelativePath, item.Expected, item.Input, token,
                    item.BaseRevision ?? throw new InvalidOperationException("Create a fresh proposal for this edit."));
            case ProjectToolKind.Create:
                var create = folder.FileTarget(item.Target, item.FullAccess);
                return await create.Folder.WriteAsync(create.RelativePath, item.Input, token, createOnly: true);
            case ProjectToolKind.GitStatus:
                return await folder.ReadGitChangesAsync(diff: false, token);
            case ProjectToolKind.GitDiff:
                return await folder.ReadGitChangesAsync(diff: true, token);
            case ProjectToolKind.Command:
                if (item.FullAccess)
                {
                    if (await HashProjectExecutableAsync(item.Target, token) != item.Expected)
                        throw new IOException("The executable changed after submission. Create a new proposal.");
                    var result = await folder.RunAsync(item.Target, ProjectCommandArguments(item.Input), token);
                    if (result.Split('\n', 2)[0].TrimEnd('\r') != "Exit code 0")
                        throw new InvalidOperationException(result);
                    return result;
                }
                return await RunIsolatedProjectCommandAsync(item, token);
            case ProjectToolKind.Plugin:
                var call = JsonSerializer.Deserialize<PluginCall>(item.Input)
                    ?? throw new InvalidDataException("This tool proposal has invalid arguments.");
                var plugin = plugins.List().FirstOrDefault(plugin => plugin.Enabled && plugin.Id == item.Target &&
                    plugin.Revision == item.Expected) ?? throw new InvalidOperationException("The approved plugin revision is unavailable.");
                using (var pluginLease = projectPermissions.Authorize(item.ProjectId, ProjectCapability.Plugin,
                    PluginScope(plugin), allowOnce: false, token))
                {
                    var response = await plugins.CallToolAsync(item.Target, item.Expected, call.Name, call.Arguments, pluginLease.Token);
                    if (response.IsError)
                        throw new InvalidOperationException(response.Result.GetRawText());
                    return response.Result.GetRawText();
                }
            default:
                throw new InvalidOperationException("Unsupported project tool.");
        }
    }

    private static string PluginScope(McpPlugin plugin) => $"Use {plugin.Id} · {plugin.Revision}";

    private void ChooseProjectPluginAccess(ChatProject project, Button anchor)
    {
        var menu = CreateHistoryMenu(anchor);
        foreach (var plugin in plugins.List().Where(item => item.Enabled))
        {
            var scope = PluginScope(plugin);
            var current = projectPermissions.Grants().FirstOrDefault(item => item.ProjectId == project.Id &&
                item.Capability == ProjectCapability.Plugin && item.Resource == scope);
            AddMenuAction(menu, plugin.Name, () =>
            {
                if (current is null)
                    projectPermissions.Grant(project.Id, ProjectCapability.Plugin, scope);
                else
                    projectPermissions.Revoke(current.Id);
            }, isChecked: current is not null);
        }
        if (menu.Items.Count == 0)
            AddMenuAction(menu, "Manage plugins…", () => ShowPage(PluginsPanel));
        menu.IsOpen = true;
    }

    private async Task<string> DiscoverPluginToolsAsync(Guid projectId, CancellationToken token)
    {
        if (!projectPermissions.IsEnabled(ProjectCapability.Plugin))
            throw new UnauthorizedAccessException("Local plugins are paused in Permissions.");
        var results = new List<string>();
        foreach (var plugin in plugins.List().Where(item => item.Enabled &&
            projectPermissions.Allows(projectId, ProjectCapability.Plugin, PluginScope(item))))
        {
            token.ThrowIfCancellationRequested();
            results.Add($"{plugin.Name} · {plugin.Id}");
            try
            {
                using var scope = projectPermissions.Authorize(projectId, ProjectCapability.Plugin, PluginScope(plugin), false, token);
                foreach (var tool in await plugins.ListToolsAsync(plugin.Id, scope.Token))
                    results.Add($"{tool.Name}\n{tool.Description}\n{tool.InputSchema.GetRawText()}");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                results.Add(error.Message);
            }
        }
        return results.Count == 0 ? "Enable a local plugin on the Plugins page and under Project plugin access." : string.Join("\n\n", results);
    }

    private static async Task<byte[]> ReadExecutableAsync(string path, CancellationToken token)
    {
        await using var input = File.OpenRead(path);
        const int maxBytes = 64 * 1024 * 1024;
        if (input.Length is <= 0 or > maxBytes)
            throw new IOException("An isolated executable must be between 1 byte and 64 MiB.");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private async Task<string> RunIsolatedProjectCommandAsync(ProjectToolProposal item, CancellationToken token)
    {
        var data = await ReadExecutableAsync(item.Target, token);
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(item.Expected, StringComparison.Ordinal))
            throw new IOException("The executable changed after review. Create a new proposal.");
        var staging = Directory.CreateDirectory(Path.Combine(DataDirectory, "tool-scratch", Guid.NewGuid().ToString("N"))).FullName;
        var executable = Path.Combine(staging, "tool.exe");
        try
        {
            await File.WriteAllBytesAsync(executable, data, token);
            using var container = new AppContainerSession(staging);
            var result = await container.RunAsync(executable, ProjectCommandArguments(item.Input), TimeSpan.FromSeconds(25), token);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"The command exited with code {result.ExitCode}.\n{result.Output}");
            return $"Exit code 0\n{result.Output}";
        }
        finally
        {
            File.Delete(executable);
            Directory.Delete(staging);
        }
    }

    private static string[] ProjectCommandArguments(string input) =>
        input.Length == 0 ? [] : input.ReplaceLineEndings("\n").Split('\n');

    private static async Task<string> HashProjectExecutableAsync(string path, CancellationToken token)
    {
        await using var executable = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(executable, token));
    }

    private void PublishProjectTool(ProjectToolProposal proposal, string text)
    {
        if (proposal.ChatId is not { } id || Projects.GetConversationProject(id)?.Id != proposal.ProjectId)
            return;
        var prompt = $"Project tool · {proposal.Kind}" + (proposal.Target.Length > 0 ? $" · {proposal.Target}" : "");
        var reply = store.BeginTurn(id, prompt, "Local project tools", preserveDraft: true);
        store.SaveReply(reply with { Status = ReplyStatus.Completed, Text = text });
        if (selected?.Id == id)
        {
            RefreshHistory(id);
            RenderTranscript(store.ReadMessages(id));
        }
    }

    private sealed record PluginCall(string Name, JsonElement Arguments);
}
