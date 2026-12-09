using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arcanum.Core;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private static CustomPopupPlacement[] PlaceContextPreview(Size panel, Size anchor, Point offset) =>
    [
        new(new Point(anchor.Width - panel.Width, anchor.Height + 7), PopupPrimaryAxis.Horizontal),
        new(new Point(anchor.Width - panel.Width, -panel.Height - 7), PopupPrimaryAxis.Horizontal)
    ];

    private void Context_Click(object sender, RoutedEventArgs e)
    {
        if (ContextPreview.IsOpen)
        {
            ContextPreview.IsOpen = false;
            return;
        }

        ModelMenu.IsOpen = false;
        PerformHistoryAction("Chat context", () =>
        {
            var project = EffectiveProject();
            var messages = ReadContextHistory();
            var included = messages.Count(message => !excludedContext.Contains(message.Id));
            ContextPreviewScope.Text = project?.Name ?? "Standalone chat";
            ContextPreviewMessages.Text = messages.Length > 0
                ? $"{included} of {messages.Length} branch messages included"
                : EmptyContextHistory.Text;
            ContextPreviewProject.Visibility = project is null ? Visibility.Collapsed : Visibility.Visible;
            if (project is not null)
            {
                var fields = new[]
                {
                    (includeProjectInstructions, project.Instructions),
                    (includeProjectSummary, project.Summary),
                    (includeProjectMemory, project.ReviewedMemory)
                }.Count(field => field.Item1 && !string.IsNullOrWhiteSpace(field.Item2));
                ContextPreviewProject.Text = fields switch
                {
                    0 => "No project guidance included",
                    1 => "1 project item included",
                    _ => $"{fields} project items included"
                };
            }
            ContextPreview.IsOpen = true;
        });
    }

    private void ViewAllContext_Click(object sender, RoutedEventArgs e)
    {
        ContextPreview.IsOpen = false;
        if (cancellation is not null || closing)
            return;
        PerformHistoryAction("Chat context", () =>
        {
            if (contextTab is null)
            {
                var project = EffectiveProject();
                ContextScope.Text = project?.Name ?? "Standalone chat";
                ProjectContext.Visibility = project is null ? Visibility.Collapsed : Visibility.Visible;
                if (project is not null)
                {
                    SetProjectContextField(UseInstructions, InstructionsText, project.Instructions, includeProjectInstructions);
                    SetProjectContextField(UseSummary, SummaryText, project.Summary, includeProjectSummary);
                    SetProjectContextField(UseMemory, MemoryText, project.ReviewedMemory, includeProjectMemory);
                }
                SetContextMessages(ReadContextHistory(), excludedContext);
                contextTab = AddWorkspaceTab("Context", ContextInspector);
            }
            SelectWorkspaceTab(contextTab);
            RefreshContextControls(idle: true);
            contextTab.Item.Focus();
        });
    }

    private static void SetProjectContextField(CheckBox toggle, TextBlock description, string text, bool included)
    {
        var present = !string.IsNullOrWhiteSpace(text);
        toggle.IsEnabled = present;
        toggle.IsChecked = present && included;
        description.Text = present ? text : "None saved";
    }

    private ChatMessage[] ReadContextHistory() => selected is { } conversation
        ? store.ReadMessages(conversation.Id).Where(message => message.Role == ChatRole.User ||
            message.Role == ChatRole.Assistant && message.Status == ReplyStatus.Completed &&
            !string.IsNullOrWhiteSpace(message.Text)).ToArray()
        : [];

    private void SetContextMessages(ChatMessage[] history, IReadOnlySet<Guid> excluded)
    {
        ContextMessages.ItemsSource = history.Select(message => new ContextMessage(message, !excluded.Contains(message.Id))).ToArray();
        EmptyContextHistory.Visibility = history.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshOpenContext()
    {
        if (contextTab is null || closing)
            return;
        // Keep pending choices while adding the completed turn to the inspector.
        PerformHistoryAction("Chat context", () =>
            SetContextMessages(ReadContextHistory(), UncheckedContextMessages().ToHashSet()));
    }

    private IEnumerable<Guid> UncheckedContextMessages() =>
        ContextMessages.Items.OfType<ContextMessage>().Where(message => !message.Included).Select(message => message.Id);

    private void RefreshContextControls(bool idle)
    {
        ContextButton.IsEnabled = ContextEditor.IsEnabled = idle;
        ApplyContextButton.IsEnabled = idle && (ContextMessages.HasItems ||
            ProjectContext.Visibility == Visibility.Visible && (UseInstructions.IsEnabled || UseSummary.IsEnabled || UseMemory.IsEnabled));
        if (!idle)
            ContextPreview.IsOpen = false;
    }

    private void ApplyContext_Click(object sender, RoutedEventArgs e)
    {
        if (cancellation is not null || closing || !ContextInspector.IsVisible)
            return;
        excludedContext.Clear();
        excludedContext.UnionWith(UncheckedContextMessages());
        if (ProjectContext.IsVisible)
        {
            includeProjectInstructions = UseInstructions.IsChecked == true;
            includeProjectSummary = UseSummary.IsChecked == true;
            includeProjectMemory = UseMemory.IsChecked == true;
        }
        CloseContext_Click(sender, e);
        ScheduleContextUpdate();
    }

    private void CloseContext_Click(object sender, RoutedEventArgs e)
    {
        CloseContext();
        if (ContextButton.IsEnabled)
            ContextButton.Focus();
        else
            Composer.Focus();
    }

    private void CloseContext()
    {
        ContextPreview.IsOpen = false;
        if (contextTab is { } tab)
        {
            contextTab = null;
            RemoveWorkspaceTab(tab);
        }
        ContextMessages.ItemsSource = null;
    }

    private void ComposerSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ModelPickerLabel.MaxWidth = Math.Clamp(e.NewSize.Width - 162, 32, 174);
    }

    private sealed class ContextMessage(ChatMessage message, bool included)
    {
        public Guid Id => message.Id;
        public bool Included { get; set; } = included;
        public string Label
        {
            get
            {
                var text = message.Text.Replace('\n', ' ').Replace('\r', ' ');
                var length = text.Length > 130 && char.IsHighSurrogate(text[129]) ? 129 : 130;
                var preview = text.Length > length ? text[..length] + "…" : text;
                return (message.Role == ChatRole.User ? "You · " : "Assistant · ") + preview;
            }
        }
    }
}
