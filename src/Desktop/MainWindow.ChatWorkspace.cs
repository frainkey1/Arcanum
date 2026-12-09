using System.IO;
using System.Windows;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private ChatWorkspace chatWorkspace;
    private WorkspaceModelPreferences codePreferences = new();
    private WorkspaceModelPreferences workPreferences = new();
    private readonly Dictionary<ChatWorkspace, ChatProject?> workspaceProjectFilters = new();

    private sealed record WorkspaceModelPreferences(string? ChatModel = null, string? ActionModel = "",
        string? VisionModel = null, string? Projector = null, Guid? LastChat = null);

    private string? PrimaryWorkspaceModel => chatWorkspace == ChatWorkspace.Chat ? modelPath : SpecializedModels(chatWorkspace).ChatModel;
    private Guid? LastWorkspaceChat => chatWorkspace == ChatWorkspace.Chat ? desktopPreferences.LastChat : SpecializedModels(chatWorkspace).LastChat;

    private WorkspaceModelPreferences SpecializedModels(ChatWorkspace workspace) =>
        workspace == ChatWorkspace.Work ? workPreferences : codePreferences;

    private void SetSpecializedModels(ChatWorkspace workspace, WorkspaceModelPreferences preferences)
    {
        if (workspace == ChatWorkspace.Work)
            workPreferences = preferences;
        else
            codePreferences = preferences;
    }

    private static string WorkspaceDisplayName(ChatWorkspace workspace) => workspace switch
    {
        ChatWorkspace.Code => "Arc Code",
        ChatWorkspace.Work => "Arc Work",
        _ => "Arc Chat"
    };

    private void ChatWorkspacePicker_Click(object sender, RoutedEventArgs e)
    {
        var menu = CreateHistoryMenu(ChatWorkspacePicker);
        foreach (var workspace in Enum.GetValues<ChatWorkspace>())
            AddMenuAction(menu, WorkspaceDisplayName(workspace), () => SwitchChatWorkspace(workspace), isChecked: chatWorkspace == workspace);
        ChatWorkspacePicker.ContextMenu = menu;
        menu.IsOpen = true;
    }

    internal bool SwitchChatWorkspace(ChatWorkspace next, Conversation? target = null)
    {
        if (next == chatWorkspace || cancellation is not null || LocalRuntimeBusy || closing || !FlushDraft())
            return false;
        voiceMedia?.StopCurrentActivity();
        RememberWorkspaceChat();
        workspaceProjectFilters[chatWorkspace] = projectFilter;
        chatWorkspace = next;
        projectFilter = workspaceProjectFilters.GetValueOrDefault(next);
        if (projectFilter is { } project)
            projectFilter = target is null || Projects.GetConversationProject(target.Id)?.Id == project.Id
                ? Projects.GetProject(project.Id)
                : null;
        ProjectPickerLabel.Text = projectFilter?.Name ?? "All chats";
        modelError = null;
        workspaceShown = workspaceFullView = false;
        RefreshWorkspace();
        RefreshWorkspaceIdentity();
        HistorySearch.Clear();
        RefreshSearch();
        RefreshHistory(target?.Id ?? LastWorkspaceChat);
        DisplaySelected();
        SavePreferences();
        Composer.Focus();
        return true;
    }

    private void RememberWorkspaceChat()
    {
        if (chatWorkspace == ChatWorkspace.Chat)
            desktopPreferences = desktopPreferences with { LastChat = selected?.Id };
        else
            SetSpecializedModels(chatWorkspace, SpecializedModels(chatWorkspace) with { LastChat = selected?.Id });
    }

    private void RefreshWorkspaceIdentity()
    {
        var workspaceName = WorkspaceDisplayName(chatWorkspace);
        ChatWorkspaceLabel.Text = workspaceName;
        ChatWorkspacePicker.ToolTip = $"Switch chat workspace · {workspaceName}";
        ComposerCue.Text = $"Message {workspaceName}";
        EmptyChat.Text = chatWorkspace switch
        {
            ChatWorkspace.Code => "Start a coding chat",
            ChatWorkspace.Work => "Start a work chat",
            _ => "Start a conversation"
        };
        RefreshWorkspaceModels();
    }

    private void RefreshWorkspaceModels()
    {
        var agentModel = chatWorkspace == ChatWorkspace.Chat ? EffectiveChatModelPath : modelPath;
        var (vision, projector) = visionMedia?.SelectedPackOverrides()
            ?? VisionMediaView.ReadSelectedPackOverrides(DataDirectory);
        modelLibraryView.SetArcChatModels(modelPath, actionModelPath, vision, projector, agentModel);
        modelLibraryView.SetWorkspaceModels(ChatWorkspace.Code, codePreferences.ChatModel, codePreferences.ActionModel,
            codePreferences.VisionModel, codePreferences.Projector);
        modelLibraryView.SetWorkspaceModels(ChatWorkspace.Work, workPreferences.ChatModel, workPreferences.ActionModel,
            workPreferences.VisionModel, workPreferences.Projector);
        foreach (var workspace in Enum.GetValues<ChatWorkspace>())
            modelLibraryView.SetIntroductionStyle(workspace, GetIntroductionStyle(workspace));
    }

    private IntroductionStyle GetIntroductionStyle(ChatWorkspace workspace)
    {
        var style = workspace switch
        {
            ChatWorkspace.Code => desktopPreferences.CodeIntroduction,
            ChatWorkspace.Work => desktopPreferences.WorkIntroduction,
            _ => desktopPreferences.ChatIntroduction
        };
        return Enum.IsDefined(style) ? style : IntroductionStyle.Workspace;
    }

    private void SaveIntroductionStyle(ChatWorkspace workspace, IntroductionStyle style)
    {
        if (closing || GetIntroductionStyle(workspace) == style)
            return;
        var previous = desktopPreferences;
        desktopPreferences = workspace switch
        {
            ChatWorkspace.Code => previous with { CodeIntroduction = style },
            ChatWorkspace.Work => previous with { WorkIntroduction = style },
            _ => previous with { ChatIntroduction = style }
        };
        if (!SavePreferences())
        {
            desktopPreferences = previous;
            MessagePrompt.Show(this, "The introduction style could not be saved.", WorkspaceDisplayName(workspace),
                image: MessageBoxImage.Error);
            return;
        }
        modelLibraryView.SetIntroductionStyle(workspace, style);
        if (chatWorkspace == workspace)
            ScheduleContextUpdate();
    }

    private void RememberWorkspaceModels()
    {
        foreach (var path in new[] { codePreferences.ChatModel, codePreferences.ActionModel, workPreferences.ChatModel, workPreferences.ActionModel })
        {
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                RememberModel(path);
        }
    }

    private static WorkspaceModelPreferences UpdateLinkedWorkspaceModels(WorkspaceModelPreferences preferences,
        string original, string? replacement)
    {
        return preferences with
        {
            ChatModel = Update(preferences.ChatModel),
            ActionModel = Update(preferences.ActionModel)
        };

        string? Update(string? selectedPath) =>
            string.Equals(selectedPath, original, StringComparison.OrdinalIgnoreCase) ? replacement : selectedPath;
    }

    private void SaveWorkspaceModel(ChatWorkspace workspace, WorkspaceModelRole role, string? path)
    {
        if (closing || cancellation is not null || LocalRuntimeBusy)
            return;
        if (!string.IsNullOrEmpty(path) && (role is WorkspaceModelRole.Chat or WorkspaceModelRole.Action) &&
            ModelLibrary.AssignmentError(path, ModelAssignment.Text) is { } error)
        {
            MessagePrompt.Show(this, error, WorkspaceDisplayName(workspace), image: MessageBoxImage.Warning);
            return;
        }
        if (workspace == ChatWorkspace.Chat)
        {
            SaveArcChatModel(role, path);
            return;
        }
        var previous = SpecializedModels(workspace);
        var updated = role switch
        {
            WorkspaceModelRole.Chat => previous with { ChatModel = path },
            WorkspaceModelRole.Action => previous with { ActionModel = path },
            WorkspaceModelRole.Vision => previous with { VisionModel = path },
            WorkspaceModelRole.Projector => previous with { Projector = path },
            _ => previous
        };
        SetSpecializedModels(workspace, updated);
        if (!SavePreferences())
        {
            SetSpecializedModels(workspace, previous);
            MessagePrompt.Show(this, "The model setting could not be saved.", WorkspaceDisplayName(workspace), image: MessageBoxImage.Error);
        }
        RefreshWorkspaceModels();
        RefreshChatModelLabel();
        RefreshControls();
    }

    private void SaveArcChatModel(WorkspaceModelRole role, string? path)
    {
        if (role == WorkspaceModelRole.Action)
        {
            SaveActionModel(path);
            return;
        }

        if (role is WorkspaceModelRole.Vision or WorkspaceModelRole.Projector)
        {
            InitializeMedia();
            if (!visionMedia!.SetVisionFile(path, projector: role == WorkspaceModelRole.Projector))
                MessagePrompt.Show(this, "The vision settings could not be saved.", "Arc Chat", image: MessageBoxImage.Error);
            return;
        }

        var previous = modelPath;
        modelPath = path;
        if (!SavePreferences())
        {
            modelPath = previous;
            MessagePrompt.Show(this, "The model setting could not be saved.", "Arc Chat", image: MessageBoxImage.Error);
        }
        else if (chatWorkspace == ChatWorkspace.Chat)
        {
            modelError = null;
        }
        RefreshWorkspaceModels();
        RefreshChatModelLabel();
        RefreshControls();
    }
}
