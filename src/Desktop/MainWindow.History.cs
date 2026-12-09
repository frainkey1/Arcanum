using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer draftTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private bool draftDirty;
    private bool restoringDraft;
    private ChatProject? projectFilter;
    private IReadOnlyList<ConversationBranch> branches = [];
    private readonly HashSet<Guid> excludedContext = [];
    private bool includeProjectInstructions = true;
    private bool includeProjectSummary = true;
    private bool includeProjectMemory = true;
    private ContextMenu? historyMenu;

    private IProjectStore Projects => (IProjectStore)store;

    private void InitializeHistory()
    {
        draftTimer.Tick += (_, _) => FlushDraft();
        searchTimer.Tick += (_, _) => RefreshSearch();
    }

    private void ScheduleDraftSave()
    {
        if (restoringDraft || closing || IsTemporaryChat)
            return;
        draftDirty = true;
        Restart(draftTimer);
    }

    private bool FlushDraft()
    {
        draftTimer.Stop();
        if (IsTemporaryChat || !draftDirty)
            return true;
        try
        {
            store.SaveDraft(selected?.Id, Composer.Text, projectFilter?.Id, chatWorkspace);
            draftDirty = false;
            if (ChatStatus.Text == "The draft couldn't be saved. Try again.")
                ChatStatus.Text = "";
            return true;
        }
        catch (SqliteException)
        {
            ChatStatus.Text = "The draft couldn't be saved. Try again.";
            return false;
        }
    }

    private void LoadDraft(string value)
    {
        draftTimer.Stop();
        restoringDraft = true;
        Composer.Text = value;
        Composer.CaretIndex = value.Length;
        restoringDraft = false;
        draftDirty = false;
        interruption = InterruptionRequest.Classify(value);
        draftedDuringOperation = false;
    }

    private static void Restart(DispatcherTimer timer)
    {
        timer.Stop();
        timer.Start();
    }

    private void HistorySearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (ready)
            Restart(searchTimer);
    }

    private void RefreshSearch()
    {
        searchTimer.Stop();
        if (closing)
            return;
        PerformHistoryAction("Search chats", () =>
        {
            var searching = !string.IsNullOrWhiteSpace(HistorySearch.Text);
            ConversationSearchMatch[] matches = [];
            if (searching)
            {
                var archived = ReadArchivedIds();
                matches = store.SearchConversations(HistorySearch.Text, projectFilter?.Id, HistoryWorkspaceFilter)
                    .Where(result => !archived.Contains(result.ConversationId)).ToArray();
            }
            History.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            HistoryMatches.ItemsSource = matches;
            HistoryMatches.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            NoHistoryMatches.Visibility = searching && matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private void HistoryMatch_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryMatches.SelectedItem is not ConversationSearchMatch result || cancellation is not null || !FlushDraft())
            return;
        PerformHistoryAction("Open search result", () =>
        {
            var target = AvailableConversations().FirstOrDefault(item => item.Id == result.ConversationId);
            if (target is null || (target.Workspace != chatWorkspace && !SwitchChatWorkspace(target.Workspace, target)))
            {
                HistoryMatches.SelectedItem = null;
                return;
            }
            if (result.MessageId is { } message)
                store.SelectMessage(target.Id, message);
            RefreshHistory(target.Id);
            DisplaySelected();
            if (result.MessageId is { } messageTarget && transcript.FirstOrDefault(item => item.Id == messageTarget) is { } item)
                Transcript.ScrollIntoView(item);
        });
    }

    private ChatWorkspace? HistoryWorkspaceFilter => chatWorkspace == ChatWorkspace.Chat ? null : chatWorkspace;

    private IReadOnlyList<Conversation> AvailableConversations()
    {
        if (store is SqliteConversationStore sqlite)
            return sqlite.ListActiveConversations(HistoryWorkspaceFilter, projectFilter?.Id);

        return (projectFilter is { } project ? Projects.ListProjectConversations(project.Id) : store.ListConversations())
            .Where(item => HistoryWorkspaceFilter is not { } scope || item.Workspace == scope).ToArray();
    }

    private void OpenProjects_Click(object sender, RoutedEventArgs e)
    {
        PerformHistoryAction("Open projects", () =>
        {
            var menu = CreateHistoryMenu(ProjectPickerButton);
            AddMenuAction(menu, "All chats", () => SelectProject(null), isChecked: projectFilter is null);
            foreach (var project in Projects.ListProjects())
                AddMenuAction(menu, project.Name, () => SelectProject(project), isChecked: projectFilter?.Id == project.Id);
            menu.Items.Add(new Separator { Style = (Style)FindResource("ChatMenuDivider") });
            AddMenuAction(menu, "New project…", () => CreateProject());
            if (projectFilter is { } current)
            {
                AddMenuAction(menu, "Edit project…", () => EditProject(current));
                AddMenuAction(menu, "Project sources and notes", () => ProjectWorkspace_Click(this, new RoutedEventArgs()));
                AddMenuAction(menu, "Team Workspace", () => ChooseTeamWorkspace(ProjectPickerButton, null, current));
                AddMenuAction(menu, "Project tools", () => OpenProjectTools(current));
                AddMenuAction(menu, "Project schedules", () => OpenProjectSchedules(current));
                AddMenuAction(menu, "Default skill…", () => ChooseDefaultSkill(current));
                if (chatWorkspace == ChatWorkspace.Chat)
                    AddMenuAction(menu, "Project model…", () => ChooseProjectModel(current));
                AddMenuAction(menu, "Delete project…", () => ConfirmDeleteProject(current));
            }
            AddMenuAction(menu, "Import chats…", ImportChats);
            menu.IsOpen = true;
        });
    }

    private bool SelectProject(ChatProject? project)
    {
        if (!FlushDraft())
            return false;
        projectFilter = project;
        ProjectPickerLabel.Text = project?.Name ?? "All chats";
        HistorySearch.Clear();
        RefreshSearch();
        var conversations = AvailableConversations();
        RefreshHistory(conversations.FirstOrDefault(item => item.Workspace == chatWorkspace)?.Id, conversations);
        DisplaySelected();
        return true;
    }

    private void CreateProject(Action<ChatProject>? onSelected = null)
    {
        var dialog = new ProjectDialog(this);
        if (dialog.ShowDialog() != true || dialog.Details is not { } details || !FlushDraft())
            return;

        var project = Projects.CreateProject(details);
        if (SelectProject(project))
            onSelected?.Invoke(project);
    }

    private void EditProject(ChatProject project)
    {
        var dialog = new ProjectDialog(this, project);
        if (dialog.ShowDialog() == true && dialog.Details is { } details)
        {
            projectFilter = Projects.UpdateProject(project.Id, details);
            ProjectPickerLabel.Text = projectFilter.Name;
            CloseContext();
        }
    }

    private void MoveChat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: Conversation target } || cancellation is not null)
            return;
        PerformHistoryAction("Move chat", () =>
        {
            var current = Projects.GetConversationProject(target.Id);
            var menu = CreateHistoryMenu(ProjectPickerButton);
            AddMenuAction(menu, "Standalone chat", () => MoveChat(target, null), isChecked: current is null);
            foreach (var project in Projects.ListProjects())
                AddMenuAction(menu, project.Name, () => MoveChat(target, project.Id), isChecked: current?.Id == project.Id);
            menu.IsOpen = true;
        });
    }

    private void MoveChat(Conversation target, Guid? projectId)
    {
        if (!FlushDraft())
            return;
        var selection = selected?.Id;
        var oldProject = Projects.GetConversationProject(target.Id)?.Id;
        Projects.SetConversationProject(target.Id, projectId);
        if (oldProject is { } oldId && oldId != projectId)
            conversationToolApprovals.Remove((oldId, target.Id));
        RefreshHistory(selection);
        if (selected?.Id != selection)
            DisplaySelected();
        else if (target.Id == selection)
        {
            ResetContextSelection();
            RefreshProjectResearchScope();
        }
        RefreshSearch();
    }

    private void ImportChats()
    {
        var dialog = new OpenFileDialog { Title = "Import chats", Filter = "Conversation exports (*.json)|*.json" };
        if (dialog.ShowDialog(this) != true || !FlushDraft())
            return;
        var preview = ConversationTransfer.Read(dialog.FileName);
        if (preview.Conversations.Count == 0)
        {
            MessagePrompt.Show(this, "There are no supported chats in this file.", "Import chats", MessageBoxButton.OK);
            return;
        }
        var titles = preview.Conversations.Take(5).Select(item => item.Title);
        var details = string.Join(Environment.NewLine, titles.Concat(preview.Notices.Take(5)));
        var destination = projectFilter is null ? "standalone chats" : $"the {projectFilter.Name} project";
        if (MessagePrompt.Show(this, $"Import {preview.Conversations.Count} chat(s) into {destination}?\n\n{details}",
            "Import chats", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        var imported = store.ImportConversations(
            preview.Conversations.Select(item => item with { Workspace = chatWorkspace }).ToArray(), projectFilter?.Id);
        HistorySearch.Clear();
        RefreshSearch();
        RefreshHistory(imported[0].Id);
        DisplaySelected();
        ChatStatus.Text = $"Imported {imported.Count} chat(s).";
    }

    private void ExportChat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: Conversation target })
            return;
        PerformHistoryAction("Export chat", () =>
        {
            var dialog = new SaveFileDialog
            {
                Title = "Export chat", FileName = "chat",
                Filter = "Arcanum archive with all branches (*.json)|*.json|Current branch as Markdown (*.md)|*.md",
                AddExtension = true, OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) != true)
                return;
            if (dialog.FilterIndex == 2)
                ConversationTransfer.WriteMarkdown(dialog.FileName, target.Title, store.ReadMessages(target.Id));
            else
                ConversationTransfer.WriteBundle(dialog.FileName, store.ExportConversation(target.Id));
            ChatStatus.Text = "Chat exported.";
        });
    }

    private ContextMenu CreateHistoryMenu(FrameworkElement anchor)
    {
        if (historyMenu is not null)
            historyMenu.IsOpen = false;
        historyMenu = new ContextMenu
        {
            Style = (Style)FindResource("ChatContextMenu"),
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom
        };
        return historyMenu;
    }

    private void AddMenuAction(ContextMenu menu, string label, Action run, bool isChecked = false)
    {
        var item = new MenuItem { Header = (isChecked ? "✓  " : "") + label.Replace("_", "__") };
        item.Click += (_, _) =>
        {
            menu.IsOpen = false;
            PerformHistoryAction(label.TrimEnd('…'), run);
        };
        menu.Items.Add(item);
    }

    private void PerformHistoryAction(string title, Action action)
    {
        try { action(); }
        catch (Exception error) when (error is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessagePrompt.Show(this, error.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RefreshBranchPicker()
    {
        branches = selected is { } chat ? store.ListBranches(chat.Id) : [];
        BranchPickerButton.Visibility = branches.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        BranchPickerButton.Content = $"Branches ({branches.Count})";
    }

    private void OpenBranches_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } chat || cancellation is not null)
            return;
        var menu = CreateHistoryMenu(BranchPickerButton);
        foreach (var (branch, index) in branches.Select((value, index) => (value, index)))
            AddMenuAction(menu, $"{index + 1} · {branch.Preview}", () =>
            {
                if (!FlushDraft())
                    return;
                store.SelectBranch(chat.Id, branch.HeadId);
                DisplaySelected();
            }, isChecked: branch.IsActive);
        menu.IsOpen = true;
    }

    private async void EditMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptItem { CanRevise: true } item })
            return;
        var dialog = new EditPromptDialog(this, item.Text);
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.Prompt))
            await GenerateBranchAsync(item.Id, dialog.Prompt);
    }

    private void ForkReply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptItem { IsCompletedReply: true } item } ||
            selected is not { } current || cancellation is not null || LocalRuntimeBusy)
            return;
        PerformHistoryAction("Branch in new chat", () =>
        {
            if (!FlushDraft())
                return;
            var (branch, identities) = store.ForkConversation(current.Id, item.Id);
            try
            {
                var generator = ChatImageGenerator();
                foreach (var result in generator.ReadHistory())
                    if (result.Scope.ConversationId == current.Id && result.Scope.MessageId is { } source &&
                        identities.TryGetValue(source, out var target))
                        generator.CopySavedResult(result, new(branch.Id, target));
            }
            catch
            {
                DeleteChatImages(branch.Id);
                store.DeleteConversation(branch.Id);
                throw;
            }
            inlineResults = null;
            RememberNewChatFolder(branch.Id);
            RefreshHistory(branch.Id);
            DisplaySelected();
            Composer.Focus();
        });
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TranscriptItem item })
            return;
        try
        {
            if (item.InlineImage is System.Windows.Media.Imaging.BitmapSource && ChatImageResults().TryGetValue(item.Id, out var path))
            {
                using var input = File.OpenRead(path);
                var bitmap = System.Windows.Media.Imaging.BitmapFrame.Create(input,
                    System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                Clipboard.SetImage(bitmap);
            }
            else if (item.HasText)
                Clipboard.SetText(item.Text);
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException or IOException or UnauthorizedAccessException)
        {
            ChatStatus.Text = "Could not copy the reply.";
        }
    }

    private Task GenerateBranchAsync(Guid messageId, string edit)
    {
        if (selected is not { } conversation || cancellation is not null)
            return Task.CompletedTask;
        if (TryGenerateImageBranch(conversation.Id, messageId, edit) is { } image)
            return image;
        if (EffectiveChatModelPath is not { } path || !ChatModelReady && !CanLoadTextModel)
            return Task.CompletedTask;
        return ExecuteAsync(async token =>
        {
            var engine = await EnsureWorkerAsync(path, token);
            await GenerateWithOriginalEvidenceAsync(conversation.Id, null, (research, excluded) =>
                chat.BranchAsync(conversation.Id, messageId, edit, engine.ForChat(ReplyEffort(engine.ModelPath)),
                    RenderReply, token, EffectiveSystemPrompt(engine.ModelPath), excluded, research));
        });
    }

    private ChatProject? EffectiveProject() => IsTemporaryChat ? null : selected is { } conversation
        ? Projects.GetConversationProject(conversation.Id)
        : projectFilter;

    internal string? EffectiveSystemPrompt(string path) =>
        IsTemporaryChat ? null : EffectiveSystemPrompt(path, ResolveChatSkill());

    private string? EffectiveSystemPrompt(string path, ChatSkill? skill) =>
        IsTemporaryChat ? null : WithProfileContext(IncludeSkill(WithModelChatSettings(ConversationSystemPrompt(), path), skill));

    private string ConversationSystemPrompt()
    {
        var workspaceName = WorkspaceDisplayName(chatWorkspace);
        var role = chatWorkspace switch
        {
            ChatWorkspace.Code => "Help with coding and project workflows. Be precise about what you observed or changed.",
            ChatWorkspace.Work => "Help draft and review documents, organize projects, and coordinate tasks. Be precise about what you observed or changed.",
            _ => "Help with everyday questions and conversation."
        };
        var greeting = GetIntroductionStyle(chatWorkspace) == IntroductionStyle.General
            ? "On an opening greeting, give a brief, friendly greeting and offer to help. Omit model and workspace names and lists of capabilities from that greeting."
            : $"On an opening greeting, briefly welcome the user to {workspaceName} and mention how you can help there.";
        var parts = new List<string>
        {
            $"The active workspace is {workspaceName}. {role}",
            $"{greeting} When the user starts with a specific task, answer it directly."
        };
        if (ReplyStylePrompt() is { } style)
            parts.Add(style);
        if (EffectiveProject() is not { } project)
            return string.Join("\n\n", parts);
        if (includeProjectInstructions && !string.IsNullOrWhiteSpace(project.Instructions))
            parts.Add($"Project instructions:\n{project.Instructions}");
        if (includeProjectSummary && !string.IsNullOrWhiteSpace(project.Summary))
            parts.Add($"Project summary:\n{project.Summary}");
        if (includeProjectMemory && !string.IsNullOrWhiteSpace(project.ReviewedMemory))
            parts.Add($"Reviewed project memory:\n{project.ReviewedMemory}");
        return string.Join("\n\n", parts);
    }

    private IReadOnlySet<Guid> OmittedContext() => excludedContext.ToHashSet();

    private void ResetContextSelection()
    {
        chatSelectionVersion++;
        CloseContext();
        excludedContext.Clear();
        includeProjectInstructions = includeProjectSummary = includeProjectMemory = true;
    }
}
