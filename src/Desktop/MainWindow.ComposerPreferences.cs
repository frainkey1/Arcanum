using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Arcanum.Core;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private readonly DispatcherTimer composerContextTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CancellationTokenSource? contextCountCancellation;
    private readonly ObservableCollection<QueuedFollowUp> pendingFollowUps = [];
    private bool acceptingFollowUps;
    private bool drainingFollowUps;
    private string previewSource = "";
    private static readonly Regex DraftInlineFormatting = new(
        @"(?<code>\x60[^\x60]+\x60)|(?<bold>\*\*[^*]+\*\*)|(?<italic>\*[^*]+\*)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private void UpdateComposerPreferences()
    {
        TypingAssist.SetIsEnabled(this, desktopPreferences.TypingAssistance);
        ContextMeter.Visibility = desktopPreferences.ShowContextUsage ? Visibility.Visible : Visibility.Collapsed;
        Composer.ToolTip = desktopPreferences.ControlEnterSends
            ? "Ctrl+Enter sends. Enter adds a new line." : "Enter sends. Shift+Enter adds a new line.";
        PreferredFollowUpButton.Content = desktopPreferences.PreferSteer ? "Steer" : "Queue";
        AlternateFollowUpButton.Content = desktopPreferences.PreferSteer ? "Queue instead" : "Steer instead";
        ScheduleContextUpdate();
    }

    private void UpdateComposerPreview()
    {
        var preview = !desktopPreferences.PlainComposer && Composer.Text.Length > 0;
        ComposerFormattingPreview.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
        if (!preview || Composer.Text == previewSource)
            return;

        previewSource = Composer.Text;
        var displayed = previewSource.Length <= 8192 ? previewSource : previewSource[..8192] + "…";
        var document = new FlowDocument { PagePadding = new Thickness(4) };
        var codeBlock = false;
        foreach (var line in displayed.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("\x60\x60\x60", StringComparison.Ordinal))
            {
                codeBlock = !codeBlock;
                continue;
            }

            var paragraph = new Paragraph { Margin = new Thickness(0) };
            document.Blocks.Add(paragraph);
            if (codeBlock)
            {
                paragraph.FontFamily = new FontFamily("Consolas");
                paragraph.Inlines.Add(new Run(line));
                continue;
            }

            var headingLength = line.Length - line.TrimStart('#').Length;
            var content = line;
            if (headingLength is >= 1 and <= 6 && line.Length > headingLength && line[headingLength] == ' ')
            {
                paragraph.FontWeight = FontWeights.SemiBold;
                paragraph.FontSize = Math.Max(14, 22 - 2 * headingLength);
                content = line[(headingLength + 1)..];
            }

            var offset = 0;
            foreach (Match match in DraftInlineFormatting.Matches(content))
            {
                paragraph.Inlines.Add(new Run(content[offset..match.Index]));
                if (match.Groups["code"].Success)
                    paragraph.Inlines.Add(new Run(match.Value[1..^1]) { FontFamily = new FontFamily("Consolas") });
                else if (match.Groups["bold"].Success)
                    paragraph.Inlines.Add(new Run(match.Value[2..^2]) { FontWeight = FontWeights.Bold });
                else
                    paragraph.Inlines.Add(new Run(match.Value[1..^1]) { FontStyle = FontStyles.Italic });
                offset = match.Index + match.Length;
            }
            paragraph.Inlines.Add(new Run(content[offset..]));
        }
        ComposerFormattingPreview.Document = document;
    }

    private void ScheduleContextUpdate()
    {
        UpdateComposerPreview();
        composerContextTimer.Stop();
        contextCountCancellation?.Cancel();
        if (IsTemporaryChat)
        {
            ContextMeter.Text = "";
            return;
        }
        if (!desktopPreferences.ShowContextUsage || closing)
            return;
        if (!ModelReady)
        {
            ContextMeter.Text = "";
            return;
        }
        if (ContextMeter.Text.Length == 0)
            ContextMeter.Text = $"Context · {worker?.ContextSize:N0}";
        if (cancellation is null)
            composerContextTimer.Start();
    }

    private async Task UpdateContextUsageAsync()
    {
        composerContextTimer.Stop();
        if (IsTemporaryChat || !desktopPreferences.ShowContextUsage || !ChatModelReady || closing || cancellation is not null || worker is not { } engine)
            return;
        var omitted = OmittedContext();
        var prompt = ReadContextHistory().Where(message => !omitted.Contains(message.Id))
            .Select(message => new PromptMessage(message.Role, message.Text)).ToList();
        if (EffectiveSystemPrompt(engine.ModelPath) is { Length: > 0 } system)
            prompt.Insert(0, new PromptMessage(ChatRole.System, system));
        if (!string.IsNullOrWhiteSpace(Composer.Text))
            prompt.Add(new PromptMessage(ChatRole.User, Composer.Text.Trim()));
        if (prompt.Count == 0)
        {
            ContextMeter.Text = $"0 / {engine.ContextSize:N0}";
            return;
        }

        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        contextCountCancellation = source;
        try
        {
            var count = await engine.CountContextTokensAsync(prompt, source.Token);
            if (worker != engine || source.IsCancellationRequested || closing)
                return;
            ContextMeter.Text = $"{count:N0} / {engine.ContextSize:N0}";
            ContextMeter.ToolTip = count >= engine.ContextSize
                ? "This input exceeds the current model context. Review the included messages before sending."
                : "Input tokens for the next message";
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException
            or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (!source.IsCancellationRequested && worker == engine && !closing)
                ContextMeter.Text = $"Context · {engine.ContextSize:N0}";
        }
        finally
        {
            if (ReferenceEquals(contextCountCancellation, source))
                contextCountCancellation = null;
        }
    }

    private void UpdateFollowUpControls()
    {
        ActiveFollowUpActions.Visibility = acceptingFollowUps && cancellation is not null && !closing &&
            selected is not null && (ModelReady || chatImageRunning) && !string.IsNullOrWhiteSpace(Composer.Text) && !HasInterruptionDraft
            ? Visibility.Visible : Visibility.Collapsed;
        PendingFollowUpPanel.Visibility = !IsTemporaryChat && pendingFollowUps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PreferredFollowUp_Click(object sender, RoutedEventArgs e) => AddFollowUp(desktopPreferences.PreferSteer);
    private void AlternateFollowUp_Click(object sender, RoutedEventArgs e) => AddFollowUp(!desktopPreferences.PreferSteer);

    private void AddFollowUp(bool steer)
    {
        if (!acceptingFollowUps || cancellation is not { } active || selected is not { } conversation ||
            string.IsNullOrWhiteSpace(Composer.Text) || HasInterruptionDraft || !FlushDraft())
            return;
        var followUp = new QueuedFollowUp(conversation.Id, Composer.Text,
            IncludeSkill(ConversationSystemPrompt(), ResolveChatSkill()), OmittedContext());
        if (steer)
            pendingFollowUps.Insert(0, followUp);
        else
            pendingFollowUps.Add(followUp);
        Composer.Clear();
        FlushDraft();
        if (steer)
            active.Cancel();
        RefreshControls();
    }

    private async Task RunQueuedFollowUpsAsync(Guid conversationId)
    {
        if (drainingFollowUps)
            return;
        drainingFollowUps = true;
        try
        {
            while (!closing && !IsTemporaryChat && cancellation is null && !LocalRuntimeBusy &&
                   selected?.Id == conversationId && pendingFollowUps.FirstOrDefault(item => item.ConversationId == conversationId) is { } next)
            {
                if (ReadChatImageRequest(next.Text) is { } description)
                {
                    if (!await SendChatImageAsync(next.Text, description, () => pendingFollowUps.Remove(next)) || replyError is not null)
                        break;
                    continue;
                }
                if (EffectiveChatModelPath is not { } path || modelError is not null || !File.Exists(path))
                    break;

                await ExecuteAsync(async token =>
                {
                    var engine = await EnsureWorkerAsync(path, token);
                    var reply = chat.SendAsync(conversationId, next.Text, engine.ForChat(ReplyEffort(engine.ModelPath)), RenderReply,
                        token, WithProfileContext(WithModelChatSettings(next.SystemPrompt, engine.ModelPath)), next.Omitted);
                    pendingFollowUps.Remove(next);
                    // Save any newer draft immediately after BeginTurn clears the stored draft.
                    if (Composer.Text.Length > 0)
                    {
                        draftDirty = true;
                        FlushDraft();
                    }
                    await LearnFromChatAsync(engine, await reply, next.Text, token);
                }, allowFollowUps: true);
                if (replyError is not null)
                    break;
            }
        }
        finally
        {
            drainingFollowUps = false;
            UpdateFollowUpControls();
        }
    }

    private void EditQueuedFollowUp_Click(object sender, RoutedEventArgs e)
    {
        if (FollowUpQueueList.SelectedItem is not QueuedFollowUp item)
            return;
        if (selected?.Id != item.ConversationId || !string.IsNullOrWhiteSpace(Composer.Text))
        {
            ChatStatus.Text = "Open the original chat with an empty composer to edit this follow-up.";
            return;
        }
        RevealComposer();
        Composer.Text = item.Text;
        Composer.CaretIndex = Composer.Text.Length;
        pendingFollowUps.Remove(item);
        Composer.Focus();
        UpdateFollowUpControls();
    }

    private void RemoveQueuedFollowUp_Click(object sender, RoutedEventArgs e)
    {
        if (FollowUpQueueList.SelectedItem is QueuedFollowUp item)
            pendingFollowUps.Remove(item);
        UpdateFollowUpControls();
    }

    private void RevealComposer()
    {
        if (ActiveWorkspaceTab?.Page is BrowserTabView browser)
            browser.ComposerHidden = false;
        else if (ActiveWorkspaceTab?.Page is WorkspaceStartView start)
            start.ComposerHidden = false;
        RefreshWorkspace();
    }

    private sealed record QueuedFollowUp(Guid ConversationId, string Text, string? SystemPrompt, IReadOnlySet<Guid>? Omitted)
    {
        public string Summary => string.Join(" ", Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}
