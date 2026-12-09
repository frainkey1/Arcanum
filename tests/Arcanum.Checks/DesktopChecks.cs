using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

internal static class DesktopChecks
{
    public static Task RunAsync(string runtime, string model, string scratch, bool browserOnly = false,
        bool addressAndSidebarOnly = false)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false);
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Exception? failure = null;
            // This harness supplies its own fixture-scoped windows and storage.
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await ExerciseWindowAsync(runtime, model, scratch, browserOnly, addressAndSidebarOnly); }
                catch (Exception error) { failure = error; }
                finally { app.Dispatcher.InvokeShutdown(); }
            }));
            System.Windows.Threading.Dispatcher.Run();
            if (failure is null)
                completion.SetResult();
            else
                completion.SetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task ExerciseWindowAsync(string runtime, string model, string scratch, bool browserOnly,
        bool addressAndSidebarOnly)
    {
        var directory = Path.Combine(scratch, $"control-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "chats.sqlite3");
        var preferences = Path.Combine(directory, "preferences.json");
        var store = new SqliteConversationStore(database);
        if (addressAndSidebarOnly)
        {
            var conversation = store.CreateConversation();
            var reply = store.BeginTurn(conversation.Id, "Test conversation", "Fixture");
            store.SaveReply(reply with { Text = "Test reply", Status = ReplyStatus.Completed });
        }
        Conversation? deleteTarget = null;
        var allowDelete = false;
        var window = Open(store);
        var retry = Find<Button>(window, "RetryButton");
        var composer = Find<TextBox>(window, "Composer");
        var cue = Find<TextBlock>(window, "ComposerCue");
        var status = window.ModelStatus;
        if (addressAndSidebarOnly)
        {
            try
            {
                CheckAddressAndSidebar(window);
                await CheckSuggestionTiersAsync(window);
            }
            finally { await CloseAsync(window); }
            return;
        }
        if (browserOnly)
        {
            try
            {
                OpenProfileMenuItem(window, "Settings");
                Click(Find<Button>(window, "BrowserSettingsButton"));
                await CheckBrowserAndTerminalControlsAsync(window);
                composer.Text = "Keep this draft";
                await CheckBrowserWorkspaceAsync(window, composer, Find<Button>(window, "WorkspaceToggleButton"), directory);
            }
            finally { await CloseAsync(window); }
            return;
        }
        var capture = Environment.GetEnvironmentVariable("ARCANUM_CAPTURE_LAYOUT") == "1";
        await UntilAsync(() => cue.IsVisible, () => "An empty composer should show its input cue.");
        var mediaMenu = Find<Button>(window, "MediaMenuButton").ContextMenu;
        foreach (var tool in new[] { "Subtitles", "Convert", "Office", "Assets", "Music" })
        {
            var item = mediaMenu.Items.OfType<MenuItem>().SingleOrDefault(entry => Equals(entry.Header, tool));
            Require(item is not null, $"The composer menu should expose {tool}.");
            item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            var workspace = Find<Grid>(window, "WorkspacePages");
            Require(workspace.Children.OfType<TabControl>().SingleOrDefault()?.SelectedItem is TabItem selected &&
                Equals(selected.Header, tool), $"The composer menu should open {tool} in Media.");
        }
        CloseWorkspaceTab(window);
        Require(status is { IsVisible: false }, "Chat should not show model runtime status.");
        CheckSidebar(window, capture ? directory : null);
        CheckContextLayout(window, capture ? directory : null);
        OpenProfileMenuItem(window, "Settings");
        Require(window.FindName("BrowserSettingsButton") is Button, "Settings should have a Browser section.");
        Click(Find<Button>(window, "BrowserSettingsButton"));
        Require(Find<FrameworkElement>(window, "BrowserSettingsView").IsVisible,
            "Settings should expose browser extension management.");
        await CheckBrowserAndTerminalControlsAsync(window);
        await CheckWorkspaceAsync(window, directory);
        CheckDeleteDialog(window, capture ? Path.Combine(directory, "delete-chat.png") : null);

        var composerMenu = composer.ContextMenu;
        composerMenu.PlacementTarget = composer;
        composerMenu.IsOpen = true;
        var commands = composerMenu.Items.OfType<MenuItem>().ToArray();
        Require(commands[0].Header.Equals("_Emoji") && commands[0].InputGestureText == "Win + .",
            "The composer menu should lead with the Windows emoji panel shortcut.");
        await UntilAsync(() => commands.Where(item => item.Command is not null).All(item => item.CommandTarget == composer),
            () => "Composer menu editing commands should target the draft.");
        if (capture)
            CaptureElement(composerMenu, Path.Combine(directory, "composer-menu.png"));
        composerMenu.IsOpen = false;
        composer.Text = "hey😊";
        await UntilAsync(() => DrawnEmoji(composer) == 1,
            () => "A Unicode emoji should be drawn in color in the editable composer.");
        composer.Select(composer.Text.Length, 0);
        composer.SelectedText = "🙄👁️😂";
        composer.Select(composer.Text.Length, 0);
        await UntilAsync(() => DrawnEmoji(composer) == 4,
            () => "Adding emoji to a draft should redraw every emoji in color.");
        Require(composer.Text == "hey😊🙄👁️😂", "The emoji artwork should preserve editable Unicode.");
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "composer-emoji.png"));
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "chat-empty.png"));
        Require(window.FindName("LoadModelButton") is null && window.FindName("StopButton") is null,
            "Model lifecycle should have no Load or Stop button.");
        Require(window.FindName("BackendPicker") is null, "The chat model picker must only show model choices.");
        Require(!window.CanSend && retry.Visibility == Visibility.Collapsed, "First launch must start empty and hide Retry.");
        composer.Text = "/hold";
        _ = window.SendAsync();
        Require(composer.Text.Length == 0 && store.ListConversations().Count == 0,
            "An idle interruption command must stay local.");
        OpenProfileMenuItem(window, "Settings");
        Require(Find<FrameworkElement>(window, "RuntimeView").IsVisible, "Settings should open the Runtime section.");
        Require(window.FindName("GeneralSettingsButton") is Button &&
                window.FindName("ComposerSettingsButton") is Button &&
                window.FindName("ModelLibrarySettingsButton") is Button,
            "Pass 3 settings should expose General, Composer, and Model Library.");
        Require(Find<RadioButton>(window, "AutoBackendChoice").IsChecked == true,
            "A new profile should start with backend Auto.");
        var cpu = Find<RadioButton>(window, "CpuBackendChoice");
        cpu.IsChecked = true;
        Require(File.Exists(preferences), "Runtime selection should save before importing a model.");
        var threadChoices = Find<ComboBox>(window, "CpuThreadsChoice");
        Require(threadChoices.Items.Count == Environment.ProcessorCount + 1 && threadChoices.SelectedIndex == 0,
            "CPU threads should default to Auto and offer each supported count.");
        threadChoices.SelectedIndex = 1;
        Require(File.ReadAllText(preferences).Contains("\"CpuThreads\":1", StringComparison.Ordinal),
            "Explicit CPU thread count should persist.");
        threadChoices.SelectedIndex = 0;
        if (capture)
        {
            CaptureLayout(window, Path.Combine(directory, "runtime-normal.png"));
            var size = new Size(window.Width, window.Height);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            CaptureLayout(window, Path.Combine(directory, "runtime-compact.png"));
            window.Width = size.Width;
            window.Height = size.Height;
            Console.WriteLine($"Desktop layout captures: {directory}");
        }
        Click(Find<Button>(window, "GeneralSettingsButton"));
        Require(Find<FrameworkElement>(window, "GeneralSettingsView").IsVisible, "General settings did not open.");
        Find<CheckBox>(window, "ExpandedContentOption").IsChecked = true;
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "pass3-general.png"));
        Click(Find<Button>(window, "ComposerSettingsButton"));
        Find<ComboBox>(window, "SendShortcutOption").SelectedIndex = 1;
        Find<CheckBox>(window, "ContextMeterOption").IsChecked = false;
        Find<CheckBox>(window, "PlainComposerOption").IsChecked = false;
        Require(composer.ToolTip is string tooltip && tooltip.StartsWith("Ctrl+Enter", StringComparison.Ordinal) &&
            Find<TextBlock>(window, "ContextMeter").Visibility == Visibility.Collapsed,
            "Composer preferences did not apply.");
        Click(Find<Button>(window, "ModelLibrarySettingsButton"));
        Require(Find<ContentControl>(window, "ModelLibraryPanel") is { IsVisible: true, Content: ModelLibraryView },
            "Settings did not open the Model Library.");
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "pass3-model-library.png"));
        var modelLibrary = (ModelLibraryView)Find<ContentControl>(window, "ModelLibraryPanel").Content;
        var modelTabs = (TabControl)modelLibrary.FindName("ModelTabs");
        await UntilAsync(() => ReferenceEquals(modelLibrary.FindName("ModelStatus"), status) && status.IsVisible,
            () => "The Library tab should show the live model status.");
        modelTabs.SelectedIndex = 1;
        await UntilAsync(() => !status.IsVisible, () => "The live model status should be scoped to the Library tab.");
        var catalog = (ListBox)modelLibrary.FindName("CatalogFiles");
        IEnumerable<string?> Sections() => catalog.Items.Cast<object>().Select(row =>
            System.ComponentModel.TypeDescriptor.GetProperties(row)["Section"]?.GetValue(row) as string);
        var bundledPicks = Enumerable.Repeat("Practical pick", 6);
        Require(Sections().SequenceEqual(bundledPicks.Prepend("Popular")) &&
            modelLibrary.FindName("LoadMoreCatalog") is Button { IsEnabled: true },
            "Bundled standalones and the featured publisher listing should appear while Hub files are checked.");
        catalog.SelectedIndex = 0;
        Require(modelLibrary.FindName("CatalogDetail") is TextBlock { Text: var ergo } &&
            ergo.Contains("MXFP4 Safetensors · 626 GB", StringComparison.Ordinal) && !ergo.Contains("RAM", StringComparison.Ordinal) &&
            modelLibrary.FindName("DownloadModel") is Button { IsEnabled: false } &&
            modelLibrary.FindName("RefreshGguf") is Button { IsEnabled: false } &&
            modelLibrary.FindName("PublisherPage") is Button { IsEnabled: true },
            "The featured publisher listing should show its format and size and link out without GGUF actions.");
        catalog.SelectedIndex = 1;
        Require(modelLibrary.FindName("DownloadModel") is Button { IsEnabled: true, Content: "Download" },
            "The first practical pick should show its downloadable GGUF offline.");
        var catalogOrder = (Button)modelLibrary.FindName("CatalogOrder");
        Click(catalogOrder);
        Require(Sections().SequenceEqual(bundledPicks.Append("Popular")) &&
            Equals(catalogOrder.Content, "Practical first") && catalog.SelectedIndex == 2 &&
            modelLibrary.FindName("RefreshGguf") is Button { Content: "Refresh GGUF" },
            "Practical-first ordering should use the RAM estimates and keep the selected model.");
        Click(catalogOrder);
        Require(Sections().SequenceEqual(bundledPicks.Prepend("Popular")) && Equals(catalogOrder.Content, "Popular first") && catalog.SelectedIndex == 1,
            "The catalog order control should restore popular-first ordering.");
        await CheckCatalogRefreshAsync(directory);
        await CheckDownloadCompletionAsync(directory);
        modelTabs.SelectedIndex = 0;
        Click(Find<Button>(window, "DeveloperSettingsButton"));
        Require(Find<ContentControl>(window, "DeveloperPanel") is { IsVisible: true, Content: DeveloperApiSettingsView },
            "Settings did not open the Developer API.");
        var windowCount = Application.Current.Windows.Count;
        Click(Find<Button>(window, "DiagnosticsSettingsButton"));
        var diagnosticsPanel = Find<ContentControl>(window, "DiagnosticsPanel");
        Require(diagnosticsPanel.IsVisible && diagnosticsPanel.Content is FrameworkElement &&
            !Find<ContentControl>(window, "DeveloperPanel").IsVisible && Application.Current.Windows.Count == windowCount,
            "Diagnostics should open inside Settings without creating another window.");
        var diagnostics = (FrameworkElement)diagnosticsPanel.Content;
        var report = (TextBox)diagnostics.FindName("Report");
        var saveReport = (Button)diagnostics.FindName("SaveReportButton");
        await UntilAsync(() => report.Text.Contains("\"reportVersion\"", StringComparison.Ordinal) && saveReport.IsEnabled,
            () => "The Diagnostics page did not capture an exportable report.");
        Click((Button)diagnostics.FindName("LibraryButton"));
        Require(Find<ContentControl>(window, "ModelLibraryPanel").IsVisible && !diagnosticsPanel.IsVisible,
            "Open Model Library should navigate from Diagnostics to the Settings model library.");
        Click(Find<Button>(window, "RuntimeSettingsButton"));
        Click(Find<Button>(window, "OpenRuntimeDiagnosticsButton"));
        Require(diagnosticsPanel.IsVisible && Application.Current.Windows.Count == windowCount,
            "The Runtime shortcut should open the same Diagnostics page.");
        Click(Find<Button>(window, "HomeButton"));
        composer.Text = "**Formatting sample**";
        var formatted = Find<RichTextBox>(window, "ComposerFormattingPreview");
        Require(formatted.IsVisible && ((Paragraph)formatted.Document.Blocks.FirstBlock).Inlines.OfType<Run>()
                .Any(run => run.Text == "Formatting sample" && run.FontWeight == FontWeights.Bold) &&
            composer.Text == "**Formatting sample**", "Formatted preview changed or failed to render a literal draft.");
        composer.Clear();
        Click(Find<Button>(window, "ModelPickerButton"));
        Click(Find<Button>(window, "OpenModelLibraryButton"));
        Require(Find<ContentControl>(window, "ModelLibraryPanel").IsVisible, "The composer picker did not open the Model Library.");
        Click(Find<Button>(window, "ChatSettingsButton"));
        Require(Find<FrameworkElement>(window, "ChatSettingsView").IsVisible, "Settings should have a Chat section.");
        var preview = Find<ReplyText>(window, "ReplyStylePreview");
        Require(Find<RadioButton>(window, "EmojiOffChoice").IsChecked == true, "Reply style should start off.");
        Find<RadioButton>(window, "EmojiOccasionalChoice").IsChecked = true;
        Require(preview.ContentText.EndsWith("😊", StringComparison.Ordinal), "Occasional style should preview one face.");
        Find<RadioButton>(window, "EmojiExpressiveChoice").IsChecked = true;
        var previewLines = ((Paragraph)preview.Document.Blocks.FirstBlock).Inlines;
        var icons = previewLines.OfType<InlineUIContainer>().ToArray();
        Require(icons.Length == 2 && icons.All(icon => icon.Child is Image { Source: BitmapSource }),
            "The expressive preview should show two color images.");
        Require(icons.All(icon => icon.Child is Image { Width: ReplyText.InlineEmojiSize, Height: ReplyText.InlineEmojiSize }),
            "A glossy face and fire should occupy the same size inline.");
        preview.SelectAll();
        Require(preview.SelectedPlainText() == preview.ContentText, "Copying a whole reply should preserve the original text and emoji.");
        preview.Selection.Select(icons[0].ElementStart, icons[0].ElementEnd);
        Require(preview.SelectedPlainText() == "😊", "Selecting a single face should copy the corresponding Unicode emoji.");
        preview.Selection.Select(preview.Document.ContentStart, preview.Document.ContentStart);
        var palette = Find<ReplyText>(window, "EmojiPalettePreview");
        Require(((Paragraph)palette.Document.Blocks.FirstBlock).Inlines.OfType<InlineUIContainer>().Count() == 24,
            "The settings preview should render all twenty-four custom faces.");
        foreach (var emoji in new[] { "🔥", "🛠️", "👍", "👍🏻", "👍🏼", "👍🏽", "👍🏾", "👍🏿", "👩🏿‍💻", "🇺🇸", "9️⃣" })
            Require(EmojiArtwork.Find(emoji) is not null, $"The color library is missing {emoji}.");
        Require(EmojiArtwork.Find("©") is null && EmojiArtwork.Find("©️") is not null,
            "The color library should respect a text symbol's presentation.");
        var tonePicker = Find<ListBox>(window, "GestureTonePicker");
        Require(tonePicker.Items.Count == 6 && tonePicker.SelectedIndex == 0, "The gesture selector should offer five skin tones and a default.");
        tonePicker.SelectedIndex = 3;
        var samples = Find<ReplyText>(window, "EmojiExamples");
        Require(samples.ContentText.Contains("👍🏽", StringComparison.Ordinal), "The preview should use the selected gesture tone.");
        samples.SelectAll();
        Require(samples.SelectedPlainText() == samples.ContentText, "Copy should preserve the gesture's skin tone and emoji variation selectors.");
        samples.Selection.Select(samples.Document.ContentStart, samples.Document.ContentStart);
        if (capture)
        {
            CaptureLayout(window, Path.Combine(directory, "reply-style-normal.png"));
            var size = new Size(window.Width, window.Height);
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            CaptureLayout(window, Path.Combine(directory, "reply-style-compact.png"));
            window.Width = size.Width;
            window.Height = size.Height;
        }
        Click(Find<Button>(window, "HomeButton"));
        Click(Find<Button>(window, "ModelPickerButton"));
        Click(Find<Button>(window, "ChooseModelButton"));
        await UntilAsync(() => status.Text.EndsWith("Ready", StringComparison.Ordinal), () => status.Text);

        composer.Text = "hey🙂";
        await UntilAsync(() => !cue.IsVisible, () => "The prompt cue should disappear while typing.");
        await UntilAsync(() => window.CanSend, () => $"Send did not become available. {status.Text}");
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "chat-ready-to-send.png"));
        _ = window.SendAsync();
        await UntilAsync(() => store.ListConversations().FirstOrDefault() is { } current &&
            store.ReadMessages(current.Id)[^1].Status == ReplyStatus.Completed, () => "The first reply did not finish.");
        var chat = store.ListConversations().Single();
        Require(store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Completed, "The app did not persist a completed reply.");
        await UntilAsync(() => Find<Button>(window, "NewChatButton").IsEnabled,
            () => "The desktop did not finish updating after generation.");
        var newTranscript = Find<ListBox>(window, "Transcript");
        newTranscript.ScrollIntoView(newTranscript.Items[0]);
        window.UpdateLayout();
        var userRow = newTranscript.ItemContainerGenerator.ContainerFromIndex(0);
        var bubble = Descendant<Border>(userRow, "MessageSurface");
        var userActions = Descendant<StackPanel>(userRow, "UserMessageActions");
        Require(Descendant<Button>(userRow, "CopyUserMessageButton") is { IsVisible: true, ToolTip: "Copy message" } &&
            Descendant<Button>(userRow, "EditMessageButton") is { IsVisible: true, ToolTip: "Edit message" } &&
            bubble is not null && userActions is not null &&
            userActions.TranslatePoint(new Point(), newTranscript).Y >=
                bubble.TranslatePoint(new Point(0, bubble.ActualHeight), newTranscript).Y,
            "The user message should show compact Copy and Edit actions below its bubble.");
        var newTitle = Find<EmojiLabel>(window, "ChatTitle");
        await UntilAsync(() =>
                Descendant<EmojiTextBox>(newTranscript.ItemContainerGenerator.ContainerFromIndex(0), "") is { } userMessage &&
                DrawnEmoji(userMessage, fullyVisible: true) == 1,
            () => "The entire emoji should fit at the right edge of the sent bubble.");
        Require(newTitle.ContentText == "hey🙂" &&
                newTitle.Inlines.OfType<InlineUIContainer>().SingleOrDefault()?.Child is Image { Source: BitmapSource },
            "A freshly generated chat title should use color emoji.");
        const string chatModelName = "Workshop assistant";
        Require(store.ReadMessages(chat.Id)[^1].ModelKey == LlamaWorker.KeyForModelPath(model),
            "The saved reply did not retain its model identity.");
        OpenProfileMenuItem(window, "Settings");
        Click(Find<Button>(window, "ModelLibrarySettingsButton"));
        modelTabs.SelectedItem = modelLibrary.FindName("ChatModelsTab");
        var nameInput = (TextBox)modelLibrary.FindName("ChatModelNameInput");
        var originalName = ModelLibrary.Inspect(model).Name;
        await UntilAsync(() => nameInput.IsVisible && nameInput.Text == originalName,
            () => "The Chat tab did not show the selected model's original name.");
        var originalSystemPrompt = window.EffectiveSystemPrompt(model);
        nameInput.Text = chatModelName;
        Click((Button)modelLibrary.FindName("ChatSaveModelName"));
        var nameStatus = (TextBlock)modelLibrary.FindName("ChatModelNameStatus");
        Require(nameStatus.Text == "Saved.", "The Chat tab did not save the chat model name.");
        foreach (var invalidName in new[] { "Captain Shit", "Captain F.Ｕ.c.K", "a$$hole", "sh1t", "f*ck" })
        {
            nameInput.Text = invalidName;
            Click((Button)modelLibrary.FindName("ChatSaveModelName"));
            Require(nameStatus.Text == "Choose a nickname without profanity.",
                "The Chat tab should reject profanity and common disguises.");
        }
        Require(ModelNickname.ValidationError("Scunthorpe Assistant") is null &&
            ModelNickname.ValidationError("Élodie-7") is null,
            "Profanity filtering should preserve innocent names and accented letters.");
        Click(Find<Button>(window, "HomeButton"));
        Require(status.Text == $"{chatModelName} · Ready" &&
            newTranscript.Items.OfType<TranscriptItem>().Last().Label == chatModelName &&
            Find<TextBlock>(window, "ModelPickerLabel").Text == chatModelName,
            "The saved name should update the header, existing reply and model picker.");
        Require(window.EffectiveSystemPrompt(model) is { } nicknamePrompt &&
            nicknamePrompt.Contains($"nickname \"{chatModelName}\"", StringComparison.Ordinal) &&
            (originalSystemPrompt is null || nicknamePrompt.StartsWith(originalSystemPrompt, StringComparison.Ordinal)) &&
            window.EffectiveSystemPrompt(model + ".other") == originalSystemPrompt,
            "The nickname should join the existing instructions only for the renamed model.");

        CheckContextSelection(window);
        if (capture)
        {
            var size = new Size(window.Width, window.Height);
            CaptureLayout(window, Path.Combine(directory, "chat-normal.png"));
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            CaptureLayout(window, Path.Combine(directory, "chat-compact.png"));
            window.Width = size.Width;
            window.Height = size.Height;
        }

        composer.Text = "Write a long story about a railway in at least sixteen paragraphs.";
        await UntilAsync(() => window.CanSend, () => "Send did not become available for the follow-up.");
        _ = window.SendAsync();
        await UntilAsync(() => store.ReadMessages(chat.Id)[^1] is { Status: ReplyStatus.Pending, Text.Length: > 0 },
            () => "No durable partial reply appeared.");
        var streamingSize = new Size(window.Width, window.Height);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        window.Width = streamingSize.Width;
        window.Height = streamingSize.Height;
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "chat-streaming.png"));
        composer.Text = "Wait for the file before reading it.";
        Require(!window.CanSend, "A longer instruction beginning with Wait is not an interruption request.");
        composer.Text = "Thanks, that’s enough.";
        _ = window.SendAsync();
        await UntilAsync(() => store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Stopped,
            () => "The interruption request did not stop the reply.");
        Require(store.ReadMessages(chat.Id)[^1] is { Status: ReplyStatus.Stopped, Text.Length: > 0 },
            "Stop did not preserve the partial reply.");
        Require(retry.Visibility == Visibility.Collapsed, "A deliberate interruption should not display an error or Retry.");
        Require(store.ReadMessages(chat.Id).Count(message => message.Role == ChatRole.User) == 2,
            "The interruption request should not be stored as a chat prompt.");
        await CloseAsync(window);

        var interrupted = store.BeginTurn(chat.Id, "Give a short answer.", Path.GetFileName(model));
        store.SaveReply(interrupted with { Text = "Partial reply", Status = ReplyStatus.Interrupted });
        window = Open(store);
        retry = Find<Button>(window, "RetryButton");
        status = window.ModelStatus;
        await UntilAsync(() => retry.IsEnabled && retry.IsVisible && status.Text.EndsWith("Ready", StringComparison.Ordinal),
            () => "Retry did not become available in the chat after recovery.");
        Click(retry);
        await UntilAsync(() => store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Completed, () => "Retry did not finish.");
        Require(store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Completed, "Retry did not finish successfully.");
        await CloseAsync(window);

        var legacyModelPath = Path.Combine(directory, "legacy.gguf");
        var persistedOptions = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(preferences))!;
        persistedOptions["ChatModelNames"]![legacyModelPath] = "Captain Shit";
        File.WriteAllText(preferences, persistedOptions.ToJsonString());
        store = new SqliteConversationStore(database);
        window = Open(store);
        Require(window.EffectiveSystemPrompt(legacyModelPath) == window.EffectiveSystemPrompt(model + ".other"),
            "A profanity nickname stored by an older build should be ignored.");
        Require(Find<ListBox>(window, "History").Items.Count == 1, "Reopening lost the saved conversation.");
        Require(Find<ListBox>(window, "Transcript").Items.Count == 7, "Reopening lost saved messages or earlier attempts.");
        status = window.ModelStatus;
        await UntilAsync(() => status.Text.EndsWith(" · Ready", StringComparison.Ordinal) &&
            Find<Button>(window, "ModelPickerButton").IsEnabled,
            () => $"The previously selected model did not start automatically. {status.Text}");
        Require(status.Text == $"{chatModelName} · Ready" &&
            Find<ListBox>(window, "Transcript").Items.OfType<TranscriptItem>().Last().Label == chatModelName,
            "Reopening did not restore the saved name in the header and replies.");
        Require(window.EffectiveSystemPrompt(model)?.Contains(chatModelName, StringComparison.Ordinal) == true,
            "The saved nickname should be supplied to the model after a restart.");
        Click(Find<Button>(window, "ModelPickerButton"));
        var search = Find<TextBox>(window, "ModelSearch");
        var choices = Find<ListBox>(window, "ModelChoices");
        search.Text = "unmatched fixture text";
        Require(choices.Items.Count == 0, "The picker did not filter out an unrelated model name.");
        search.Text = Path.GetFileNameWithoutExtension(model);
        Require(choices.Items.Count == 1, "The picker did not find the saved model.");
        var picker = Find<Button>(window, "ModelPickerButton");
        var popup = Find<Popup>(window, "ModelMenu");
        var popupSurface = (FrameworkElement)popup.Child;
        await UntilAsync(() => PresentationSource.FromVisual(popupSurface) is not null, () => "The picker popup did not open.");
        var popupRight = popupSurface.PointToScreen(new Point(popupSurface.ActualWidth, 0)).X;
        var pickerRight = picker.PointToScreen(new Point(picker.ActualWidth, 0)).X;
        Require(Math.Abs(popupRight - pickerRight) <= 2, "The model picker popup should align with the selector's right edge.");
        OpenProfileMenuItem(window, "Settings");
        Click(Find<Button>(window, "ProfileSettingsButton"));
        Require(Find<TextBox>(window, "ProfileNameInput").Text == "Test profile", "The saved display name should reopen.");
        Click(Find<Button>(window, "HomeButton"));
        OpenProfileMenuItem(window, "Settings");
        Require(Find<RadioButton>(window, "CpuBackendChoice").IsChecked == true, "Settings should restore the saved CPU choice.");
        Click(Find<Button>(window, "GeneralSettingsButton"));
        Require(Find<CheckBox>(window, "ExpandedContentOption").IsChecked == true,
            "Settings should restore the expanded content preference.");
        Click(Find<Button>(window, "ComposerSettingsButton"));
        Require(Find<ComboBox>(window, "SendShortcutOption").SelectedIndex == 1 &&
            Find<CheckBox>(window, "ContextMeterOption").IsChecked == false &&
            Find<CheckBox>(window, "PlainComposerOption").IsChecked == false,
            "Settings should restore composer preferences.");
        Click(Find<Button>(window, "ChatSettingsButton"));
        Require(Find<RadioButton>(window, "EmojiExpressiveChoice").IsChecked == true, "Settings should restore the saved reply style.");
        Require(Find<ListBox>(window, "GestureTonePicker").SelectedIndex == 3, "Settings should restore the saved gesture skin tone.");
        Click(Find<Button>(window, "RuntimeSettingsButton"));
        Find<RadioButton>(window, "VulkanBackendChoice").IsChecked = true;
        var runtimeStatus = Find<TextBlock>(window, "RuntimeStatus");
        await UntilAsync(() => runtimeStatus.Text.Contains("Vulkan", StringComparison.Ordinal) &&
            runtimeStatus.Text.Contains("ready", StringComparison.OrdinalIgnoreCase), () => runtimeStatus.Text);
        var gpuPicker = Find<ComboBox>(window, "VulkanDeviceChoice");
        var hardwareStatus = Find<TextBlock>(window, "HardwareRecommendation");
        Require(gpuPicker.IsEnabled && gpuPicker.Items.Count > 1 && gpuPicker.SelectedIndex == 0 &&
            hardwareStatus.Text.StartsWith("Recommended by hardware detection:", StringComparison.Ordinal),
            $"Runtime should offer detected GPUs and identify the recommended adapter. {hardwareStatus.Text}");
        if (gpuPicker.Items.Count > 2)
        {
            var initialGpuStatus = runtimeStatus.Text;
            gpuPicker.SelectedIndex = 2;
            await UntilAsync(() => gpuPicker.IsEnabled && runtimeStatus.Text.StartsWith("Model ready on Vulkan ·", StringComparison.Ordinal)
                && runtimeStatus.Text != initialGpuStatus, () => runtimeStatus.Text);
            gpuPicker.SelectedIndex = 0;
            await UntilAsync(() => gpuPicker.IsEnabled && runtimeStatus.Text == initialGpuStatus, () => runtimeStatus.Text);
        }
        Click(Find<Button>(window, "OpenRuntimeDiagnosticsButton"));
        var activeDiagnostics = (FrameworkElement)Find<ContentControl>(window, "DiagnosticsPanel").Content;
        var runCpu = (Button)activeDiagnostics.FindName("CpuButton");
        var exportBenchmark = (Button)activeDiagnostics.FindName("SaveBenchmarkButton");
        var diagnosticsStatus = (TextBlock)activeDiagnostics.FindName("Status");
        await UntilAsync(() => runCpu.IsEnabled, () => diagnosticsStatus.Text);
        Click(runCpu);
        Require(((Button)activeDiagnostics.FindName("CancelButton")).IsVisible &&
            !Find<Button>(window, "RuntimePacksButton").IsEnabled, "A diagnostic benchmark should reserve the runtime and offer cancellation.");
        Click(Find<Button>(window, "RuntimeSettingsButton"));
        Click(Find<Button>(window, "OpenRuntimeDiagnosticsButton"));
        await UntilAsync(() => exportBenchmark.IsEnabled, () => diagnosticsStatus.Text);
        Require(((ListBox)activeDiagnostics.FindName("BenchmarkList")).Items.Count == 1,
            "The completed benchmark should remain available after navigating away and returning.");
        Click(Find<Button>(window, "HomeButton"));
        Find<TextBox>(window, "Composer").Text = "Respond with one word.";
        await UntilAsync(() => window.CanSend, () => $"Send did not become available. {status.Text}");
        _ = window.SendAsync();
        await UntilAsync(() => store.ReadMessages(chat.Id).Count == 9 && store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Completed,
            () => "The Vulkan follow-up did not finish.");
        Require(store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Completed, "The saved chat could not continue after switching backends.");

        composer = Find<TextBox>(window, "Composer");
        composer.Text = "Write sixteen paragraphs about a railway.";
        await UntilAsync(() => window.CanSend, () => "Send did not become available for the keyboard interruption check.");
        _ = window.SendAsync();
        await UntilAsync(() => store.ReadMessages(chat.Id).Count == 11 &&
            store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Pending,
            () => "The Vulkan reply did not start.");
        composer.Text = "A draft to keep";
        var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        composer.RaiseEvent(escape);
        await UntilAsync(() => store.ReadMessages(chat.Id)[^1].Status == ReplyStatus.Stopped,
            () => "Esc did not interrupt the Vulkan reply.");
        Require(composer.Text == "A draft to keep", "Esc should preserve unsent text.");
        await CloseAsync(window);

        var emptyChat = store.CreateConversation();
        var oldReply = store.BeginTurn(emptyChat.Id, "Say hello in one short sentence.", Path.GetFileName(model));
        store.SaveReply(oldReply with { Status = ReplyStatus.Completed });
        window = Open(store);
        var fixtureHistory = Find<ListBox>(window, "History");
        fixtureHistory.SelectedItem = fixtureHistory.Items.OfType<Conversation>().Single(item => item.Id == emptyChat.Id);
        var transcript = Find<ListBox>(window, "Transcript");
        Require(transcript.Items[1] is TranscriptItem { HasText: false, Status: ReplyStatus.Empty },
            "An older empty result should occupy its original position in the transcript.");
        Button? inlineRetry = null;
        await UntilAsync(() =>
        {
            inlineRetry = Descendant<Button>(transcript.ItemContainerGenerator.ContainerFromIndex(1), "EmptyReplyRetry");
            return inlineRetry is { IsEnabled: true, IsVisible: true };
        }, () => "An older empty reply should show an enabled Retry button in its row.");
        Require(!Find<Border>(window, "ErrorCard").IsVisible, "An empty reply should have no footer banner.");
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "chat-empty-reply.png"));
        Click(inlineRetry!);
        Require(!inlineRetry!.IsVisible, "The in-place Retry button should disappear as soon as it is invoked.");
        await UntilAsync(() => store.ReadMessages(emptyChat.Id)[^1] is { Status: ReplyStatus.Completed, Text.Length: > 0 },
            () => "Retrying an empty result should display the model’s new response.");
        var retriedMessages = store.ReadMessages(emptyChat.Id);
        Require(retriedMessages.Count == 2 && retriedMessages[1].Id == oldReply.Id,
            "Retry should reuse the reply row and preserve the original user prompt.");
        await UntilAsync(() => transcript.Items[1] is TranscriptItem { Status: ReplyStatus.Completed, HasText: true },
            () => "The new response should render in the empty reply's original position.");
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "chat-retried-reply.png"));
        await CloseAsync(window);

        var staleChat = store.CreateConversation();
        var staleReply = store.BeginTurn(staleChat.Id, "First prompt 😊", Path.GetFileName(model));
        store.SaveReply(staleReply with { Status = ReplyStatus.Completed });
        var laterReply = store.BeginTurn(staleChat.Id, "Second prompt", Path.GetFileName(model));
        store.SaveReply(laterReply with { Status = ReplyStatus.Completed, Text = "Second answer" });
        var newestReply = store.BeginTurn(staleChat.Id, "Third prompt", Path.GetFileName(model));
        store.SaveReply(newestReply with { Status = ReplyStatus.Completed });
        window = Open(store);
        fixtureHistory = Find<ListBox>(window, "History");
        fixtureHistory.SelectedItem = fixtureHistory.Items.OfType<Conversation>().Single(item => item.Id == staleChat.Id);
        transcript = Find<ListBox>(window, "Transcript");
        var title = Find<EmojiLabel>(window, "ChatTitle");
        Require(title.Inlines.OfType<InlineUIContainer>().Single().Child is Image { Source: BitmapSource },
            "The conversation title should render the same color emoji as the draft.");
        await UntilAsync(() =>
        {
            var row = transcript.ItemContainerGenerator.ContainerFromIndex(0);
            var bubble = Descendant<EmojiTextBox>(row, "");
            return bubble is not null && AdornerLayer.GetAdornerLayer(bubble)?.GetAdorners(bubble)?.Length > 0;
        }, () => "The user's sent message should render its emoji using the color artwork.");
        if (capture)
            CaptureLayout(window, Path.Combine(directory, "sent-emoji.png"));
        Require(transcript.Items.OfType<TranscriptItem>().Select(message => message.Id).SequenceEqual(
                store.ReadMessages(staleChat.Id).Where(message => message.Id != staleReply.Id).Select(message => message.Id)),
            "A later answer should hide the earlier empty retry and keep the newest unanswered retry.");

        var history = Find<ListBox>(window, "History");
        var draft = Find<TextBox>(window, "Composer");
        draft.Text = "Unsent text";
        await UntilAsync(() => history.IsEnabled, () => "History should be available after the saved model loads.");
        history.SelectedItem = history.Items.OfType<Conversation>().Single(item => item.Id == chat.Id);
        Require(draft.Text == "A draft to keep", "A conversation should restore the draft saved before the window closed.");
        var historySearch = Find<TextBox>(window, "HistorySearch");
        var matches = Find<ListBox>(window, "HistoryMatches");
        historySearch.Text = "Third prompt";
        await UntilAsync(() => matches.IsVisible && matches.Items.OfType<ConversationSearchMatch>().Any(match => match.ConversationId == staleChat.Id),
            () => "The Home search field should find a message in another chat.");
        matches.SelectedItem = matches.Items.OfType<ConversationSearchMatch>().Single(match => match.ConversationId == staleChat.Id);
        Require(draft.Text == "Unsent text" && store.ReadMessages(staleChat.Id).Any(message => message.Text == "Third prompt"),
            "Opening the result should restore the matching chat and its draft.");
        historySearch.Clear();
        await UntilAsync(() => history.IsVisible, () => "Clearing search should show normal history again.");
        window.UpdateLayout();
        await DeleteFromHistoryAsync(emptyChat.Id);
        Require(deleteTarget?.Id == emptyChat.Id, "The delete menu should confirm the conversation that opened it.");
        Require(store.ReadMessages(emptyChat.Id).Count == 2,
            "Cancelling deletion should retain the chat and its messages.");
        allowDelete = true;
        await DeleteFromHistoryAsync(emptyChat.Id);
        Require(store.ListConversations().All(item => item.Id != emptyChat.Id) &&
                store.ReadMessages(emptyChat.Id).Count == 0 &&
                history.SelectedItem is Conversation remaining && remaining.Id == staleChat.Id &&
                draft.Text == "Unsent text" && transcript.Items.Count == 5,
            "Deleting another chat should remove its messages and preserve the open chat and draft.");
        await DeleteFromHistoryAsync(staleChat.Id);
        Require(history.SelectedItem is null && transcript.Items.Count == 0 && draft.Text.Length == 0 &&
                store.ReadMessages(staleChat.Id).Count == 0 && store.ReadMessages(chat.Id).Count > 0,
            "Deleting the open chat should open a blank draft and preserve other chats.");
        await CloseAsync(window);
        await CheckProjectContextAsync(runtime, directory, capture);
        Console.WriteLine("WPF passed compact Context, project and branch scope, Runtime settings, persistence, model filtering, auto-load, interruptions, inline Retry, stale retries, chat deletion, composer menu routing, and Vulkan switching.");

        async Task DeleteFromHistoryAsync(Guid conversationId)
        {
            window.UpdateLayout();
            var row = history.Items.OfType<Conversation>().Single(item => item.Id == conversationId);
            var container = (ListBoxItem)history.ItemContainerGenerator.ContainerFromItem(row);
            var menu = container.ContextMenu;
            var action = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Delete chat…"));
            menu.PlacementTarget = container;
            menu.IsOpen = true;
            await UntilAsync(() => action.Tag is Conversation target && target.Id == conversationId,
                () => "The history menu should capture the row it opened for.");
            menu.IsOpen = false;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, action));
        }

        MainWindow Open(IConversationStore data)
        {
            var result = new MainWindow(data, runtime, preferences, 0, _ => model, (_, target) =>
            {
                deleteTarget = target;
                return allowDelete;
            })
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                Opacity = 0
            };
            var input = Find<TextBox>(result, "Composer");
            var paste = input.ContextMenu.Items.OfType<MenuItem>().Single(item => item.Command == ApplicationCommands.Paste);
            Require(paste.CommandTarget == input, "Paste should target the composer.");
            // Query through the real command binding even when this fixture has no interactive clipboard.
            _ = ApplicationCommands.Paste.CanExecute(null, input);
            result.Show();
            return result;
        }
    }

    private static void CheckAddressAndSidebar(Window window)
    {
        using var browser = new BrowserTabView(() => throw new InvalidOperationException("This check only needs the address bar."));
        var address = (TextBox)browser.FindName("AddressBox");
        address.Text = "https://example.com/a-page?q=test#section";
        address.Select(8, 7);
        var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Control.PreviewMouseDoubleClickEvent
        };
        address.RaiseEvent(click);
        Require(click.Handled && address.SelectedText == address.Text, "Double-click should select the whole URL.");

        var history = Find<ListBox>(window, "History");
        var logo = Find<Viewbox>(window, "SidebarArcanumMark");
        Require(history.Items.Count == 1 && logo.IsVisible && !logo.IsHitTestVisible,
            "The sidebar logo should remain visible behind a populated history list.");
        var search = Find<TextBox>(window, "HistorySearch");
        search.Text = "no matching fixture";
        Require(logo.IsVisible, "Filtering conversations should keep the sidebar logo visible.");
        Console.WriteLine("Address double-click selection and sidebar logo checks passed.");
    }

    private static async Task CheckSuggestionTiersAsync(Window owner)
    {
        var reply = new TaskCompletionSource<string[]>();
        var input = new TextBox();
        var fixture = new Window { Owner = owner, Width = 360, Height = 120, Content = input };
        Uri? opened = null;
        string? searched = null;
        var suggestions = new BrowserSearchSuggestions(input, BrowserTabView.IsPredictionQuery, query => searched = query,
            (_, token) => reply.Task.WaitAsync(token),
            prefix => prefix == "git" ? [new Uri("https://www.github.com/"), new Uri("https://github.com/frainkey1/Arcanum")] : [],
            uri => opened = uri);
        var list = (ListBox)typeof(BrowserSearchSuggestions).GetField("list", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(suggestions)!;
        try
        {
            fixture.Show();
            await UntilAsync(() => input.Focus() && input.IsKeyboardFocusWithin, () => "The suggestion fixture needs keyboard focus.");
            input.Text = "git";
            Require(Groups().SequenceEqual(new[] { ("Favorites", 2), ("Suggestions", 1) }),
                $"Expected history first and no duplicate GitHub homepage. Found {string.Join(", ", Groups())}.");
            Require(suggestions.HandleKey(Key.Down) && list.SelectedIndex == 0, "Down should start on the first favorite.");
            var selected = list.SelectedItem;
            reply.SetResult(["git commands"]);
            await UntilAsync(() => list.Items.Count == 4, () => "DuckDuckGo results did not arrive.");
            Require(Groups().SequenceEqual(new[] { ("Favorites", 2), ("Suggestions", 1), ("Searches", 1) }) &&
                    ReferenceEquals(selected, list.SelectedItem),
                "Searches should append after the site tiers without moving the selected row.");
            Require(suggestions.HandleKey(Key.Enter) && opened?.Host == "www.github.com" && searched is null,
                "Enter should open the selected favorite.");
            input.Text = "you";
            Require(Groups().SequenceEqual(new[] { ("Suggestions", 1) }),
                "Known sites should appear without history and empty sections should be omitted.");
            Require(suggestions.HandleKey(Key.Down) && suggestions.HandleKey(Key.Enter) && opened?.Host == "www.youtube.com",
                "Enter should navigate to the selected general site.");
            input.Text = "git";
            await UntilAsync(() => list.Items.Count == 4, () => "The search tier did not reappear.");
            for (var index = 0; index < list.Items.Count; index++)
                Require(suggestions.HandleKey(Key.Down), "Down should move through suggestion rows without selecting headers.");
            Require(suggestions.HandleKey(Key.Enter) && searched == "git commands",
                "Enter on a Searches row should submit its DuckDuckGo query.");
            Console.WriteLine("Address suggestions passed tier ordering, deduplication, stable selection, and keyboard submission.");
        }
        finally { fixture.Close(); }

        (string, int)[] Groups() => list.Items.Groups?.Cast<CollectionViewGroup>()
            .Select(group => ((string)group.Name, group.ItemCount)).ToArray() ?? [];
    }

    private static void CheckSidebar(Window window, string? captureDirectory)
    {
        Require(window.FindName("HomeButton") is Button { IsVisible: true },
            "The sidebar should show Home when chat is open.");
        var home = Find<Button>(window, "HomeButton");
        Require(window.FindName("SidebarToggleButton") is Button, "The conversation pane needs a collapse control.");
        var toggle = Find<Button>(window, "SidebarToggleButton");
        var chatView = Find<FrameworkElement>(window, "ChatView");
        var composer = Find<TextBox>(window, "Composer");
        window.UpdateLayout();
        var expandedWidth = chatView.ActualWidth;
        composer.Text = "Keep this draft";
        Click(toggle);
        window.UpdateLayout();
        Require(!Find<ListBox>(window, "History").IsVisible && chatView.ActualWidth > expandedWidth,
            "Collapsing should hide the conversation pane and give its width to the chat.");
        Require(Find<Button>(window, "CompactNewChatButton").IsVisible && composer.Text == "Keep this draft",
            "Compact New chat should stay available while the draft is preserved.");

        var menu = OpenProfileMenu(window);
        if (captureDirectory is not null)
            CaptureElement(menu, Path.Combine(captureDirectory, "profile-menu.png"));
        Require(menu.Items.OfType<MenuItem>().Select(item => item.Header).SequenceEqual(new[] { "Settings" }),
            "The rail menu should offer Settings as the route to Profile.");
        ChooseProfileMenuItem(menu, "Settings");
        Click(Find<Button>(window, "ProfileSettingsButton"));
        var name = Find<TextBox>(window, "ProfileNameInput");
        Require(name.IsVisible, "Profile should open its local display name editor.");
        name.Text = " Test profile ";
        Click(Find<Button>(window, "SaveProfileButton"));
        Require(name.Text == "Test profile", "Saving the profile should trim the display name.");
        Require(home.IsVisible && !toggle.IsVisible && window.FindName("BackToChatButton") is null,
            "Home should stay in the rail on secondary pages alongside page-appropriate actions.");
        OpenProfileMenuItem(window, "Settings");
        Require(home.IsVisible && Find<FrameworkElement>(window, "RuntimeView").IsVisible && !name.IsVisible,
            "The shared profile menu should navigate directly from Profile to Settings.");
        Click(home);
        Require(!Find<ListBox>(window, "History").IsVisible && composer.Text == "Keep this draft",
            "Home should restore chat with its compact sidebar and the existing draft.");
        if (captureDirectory is not null)
            CaptureLayout(window, Path.Combine(captureDirectory, "sidebar-collapsed.png"));
        Click(Find<Button>(window, "CompactNewChatButton"));
        Require(composer.Text.Length == 0, "Compact New chat should start a fresh draft.");
        Click(toggle);
        Require(Find<ListBox>(window, "History").IsVisible && Find<Button>(window, "NewChatButton").IsVisible,
            "Expanding should restore the conversation list and the labeled New chat button.");
    }

    private static ContextMenu OpenProfileMenu(Window window)
    {
        var button = Find<Button>(window, "ProfileMenuButton");
        Require(button.IsVisible, "The profile button should be reachable from chat.");
        Click(button);
        var menu = (ContextMenu)window.FindResource("ProfileMenu");
        Require(menu.IsOpen && menu.PlacementTarget == button, "Clicking the profile button should open its anchored menu.");
        return menu;
    }

    private static void ChooseProfileMenuItem(ContextMenu menu, string label) =>
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static void OpenProfileMenuItem(Window window, string label) => ChooseProfileMenuItem(OpenProfileMenu(window), label);

    private static void CheckDeleteDialog(Window owner, string? capturePath)
    {
        const string title = "hey🙂";
        var prompt = $"Permanently delete “{title}” and all its messages?";
        var cancelDialog = new DeleteConfirmationDialog(owner, "Delete chat", prompt);
        var message = Find<EmojiLabel>(cancelDialog, "ConfirmationMessage");
        Require(message.ContentText.Contains(title, StringComparison.Ordinal) &&
            message.Inlines.OfType<InlineUIContainer>().SingleOrDefault()?.Child is Image { Source: BitmapSource },
            "The delete confirmation should preserve the title and draw its emoji in color.");
        var cancel = Find<Button>(cancelDialog, "CancelButton");
        var confirmDialog = new DeleteConfirmationDialog(owner, "Delete chat", prompt);
        var delete = Find<Button>(confirmDialog, "DeleteButton");
        Require(cancel.IsDefault && cancel.IsCancel && !delete.IsDefault,
            "Cancel should be the safe default and Escape action.");
        Require(ShowAndClick(cancelDialog, cancel, capturePath) == false, "Cancel should decline deletion.");
        Require(ShowAndClick(confirmDialog, delete, null) == true, "Delete chat should confirm deletion.");

        static bool? ShowAndClick(DeleteConfirmationDialog dialog, Button button, string? screenshot)
        {
            dialog.Opacity = 0;
            dialog.Loaded += (_, _) =>
            {
                try
                {
                    if (screenshot is not null)
                        CaptureElement(Find<FrameworkElement>(dialog, "DialogContent"), screenshot);
                }
                finally
                {
                    Click(button);
                }
            };
            return dialog.ShowDialog();
        }
    }

    private static void CheckContextLayout(Window window, string? captureDirectory)
    {
        window.UpdateLayout();
        var context = Find<Button>(window, "ContextButton");
        var header = Find<Border>(window, "ChatHeader");
        Require(context.Content is not string && context.ToolTip is "Context" && header.ActualHeight <= 60,
            "Context should be an icon with a hover label in the compact chat header.");
        Click(context);
        var preview = Find<Popup>(window, "ContextPreview");
        Require(preview.IsOpen, "Context should open a preview at the header.");
        if (captureDirectory is not null)
            CaptureElement((FrameworkElement)preview.Child, Path.Combine(captureDirectory, "context-preview.png"));
        Click(Find<Button>(window, "ViewAllContextButton"));
        window.UpdateLayout();
        var inspector = Find<FrameworkElement>(window, "ContextInspector");
        Require(!preview.IsOpen && inspector.IsVisible, "View all should open the docked inspector and dismiss the preview.");
        var normalSize = new Size(window.Width, window.Height);
        if (captureDirectory is not null)
            CaptureLayout(window, Path.Combine(captureDirectory, "context-docked.png"));
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.UpdateLayout();
        var composer = Find<FrameworkElement>(window, "ComposerSurface");
        var root = Find<FrameworkElement>(window, "WindowLayout");
        var composerRight = composer.TranslatePoint(new Point(composer.ActualWidth, 0), root).X;
        var inspectorLeft = inspector.TranslatePoint(new Point(), root).X;
        var voice = Find<Button>(window, "VoiceChatButton");
        var voiceRight = voice.TranslatePoint(new Point(voice.ActualWidth, 0), root).X;
        var meter = Find<TextBlock>(window, "ContextMeter").TranslatePoint(new Point(), root);
        var clip = Find<Button>(window, "MediaMenuButton").TranslatePoint(new Point(), root);
        var status = Find<TextBlock>(window, "ChatStatus").TranslatePoint(new Point(), root);
        Require(clip.Y > meter.Y && clip.X < status.X && status.X < voiceRight,
            "The compact composer should show the paperclip below the meter and the status beside it.");
        Require(composer.IsVisible && composer.ActualWidth >= 190 && composerRight <= inspectorLeft &&
                voice.IsVisible && voiceRight < composerRight && window.FindName("SendButton") is null,
            "The inspector and composer should fit side by side at the minimum width.");
        if (captureDirectory is not null)
            CaptureLayout(window, Path.Combine(captureDirectory, "context-docked-compact.png"));
        window.Width = normalSize.Width;
        window.Height = normalSize.Height;
        CloseWorkspaceTab(window);
        Require(!inspector.IsVisible, "Closing the inspector should restore the full chat width.");
    }

    private static async Task CheckBrowserAndTerminalControlsAsync(Window window)
    {
        var allowBrowser = Find<CheckBox>(window, "AllowModelBrowserOption");
        var preferSiteTools = Find<CheckBox>(window, "UseBrowserSiteToolsOption");
        var devTools = Find<CheckBox>(window, "BrowserDevToolsOption");
        Require(allowBrowser.IsChecked == false && preferSiteTools.IsChecked == true && !preferSiteTools.IsEnabled &&
            devTools.IsChecked == false && Find<Button>(window, "BrowserDownloadsButton").IsEnabled,
            "Browser access and developer tools should be opt-in and downloads should be accessible.");
        Click(Find<Button>(window, "HomeButton"));
        Click(Find<Button>(window, "NewWorkspaceTabButton"));
        window.UpdateLayout();
        var terminalPages = Find<Grid>(window, "WorkspacePages");
        Click(Descendant<Button>(terminalPages, "WorkspaceTerminalButton")!);
        window.UpdateLayout();
        Descendant<TextBox>(terminalPages, "TerminalInput")!.Text = "Write-Output ('terminal-' + 'fixture')";
        Click(Descendant<Button>(terminalPages, "RunTerminalCommand")!);
        await UntilAsync(() => Descendant<TextBox>(terminalPages, "TerminalOutput")!.Text.Contains("terminal-fixture", StringComparison.Ordinal),
            () => "The workspace terminal did not execute the PowerShell fixture.");
        CloseWorkspaceTab(window);
    }

    private static async Task CheckWorkspaceAsync(Window window, string directory)
    {
        var toggle = window.FindName("WorkspaceToggleButton") as Button;
        Require(toggle is not null, "Home should have a right-edge control for the tab workspace.");
        Click(toggle!);
        var tabs = Find<ListBox>(window, "WorkspaceTabs");
        Require(tabs.IsVisible && tabs.Items.Count == 1, "Opening the workspace should start on a New tab.");
        Click(Find<Button>(window, "ContextButton"));
        Click(Find<Button>(window, "ViewAllContextButton"));
        Require(tabs.Items.Count == 2 && Find<FrameworkElement>(window, "ContextInspector").IsVisible,
            "View all should open Context alongside the existing tab.");
        var composer = Find<TextBox>(window, "Composer");
        composer.Text = "Keep this draft";
        Click(toggle!);
        Require(!tabs.IsVisible && tabs.Items.Count == 2 && composer.Text == "Keep this draft",
            "Hiding the workspace must preserve its tabs and the active draft.");
        Click(toggle!);
        Require(Find<FrameworkElement>(window, "ContextInspector").IsVisible,
            "Showing the workspace should restore the selected tab.");
        window.UpdateLayout();
        Require(window.FindName("CloseContextButton") is null &&
                Descendant<Button>((ListBoxItem)tabs.Items[0], "WorkspaceTabCloseButton") is not null,
            "Each tab should have its own close button.");
        var contextTab = tabs.SelectedItem;
        var launcher = (ListBoxItem)tabs.Items[0];
        CloseWorkspaceTab(window, launcher);
        Require(tabs.Items.Count == 1 && tabs.SelectedItem == contextTab,
            "Closing an inactive tab should leave the active tab selected.");
        Click(Find<Button>(window, "NewWorkspaceTabButton"));
        CloseWorkspaceTab(window, (ListBoxItem)contextTab);

        var path = Path.Combine(directory, "preview.txt");
        await File.WriteAllTextAsync(path, "An offline file preview");
        var pages = Find<FrameworkElement>(window, "WorkspacePages");
        window.UpdateLayout();
        var input = Descendant<TextBox>(pages, "WorkspaceInput") ?? throw new InvalidOperationException("New tab has no file or URL field.");
        Require(Descendant<Border>(input, "AddressFrame") is { CornerRadius.TopLeft: >= 16 },
            "The URL field should have pill-shaped ends.");
        Require(Find<Border>(window, "WorkspacePane") is
                { CornerRadius.TopLeft: > 0, Background: SolidColorBrush { Color.A: > 0 and < 255 } },
            "The New Tab page should use a rounded translucent background.");
        Require(Descendant<Button>(pages, "OpenWorkspaceInput") is null, "The New Tab field should open with Enter.");
        if (Environment.GetEnvironmentVariable("ARCANUM_CAPTURE_LAYOUT") == "1")
        {
            Click(Find<Button>(window, "WorkspaceFullViewButton"));
            CaptureLayout(window, Path.Combine(directory, "workspace-new-tab-full.png"));
            Click(Find<Button>(window, "WorkspaceFullViewButton"));
            CaptureLayout(window, Path.Combine(directory, "workspace-new-tab-docked.png"));
        }
        input.Text = path;
        PressEnter(input);
        await UntilAsync(() => Descendant<TextBox>(pages, "WorkspaceFileText") is { IsVisible: true },
            () => "The selected file preview did not open.");
        Require(tabs.Items.Count == 1, "Opening a file should replace its launcher tab.");
        window.UpdateLayout();
        var preview = Descendant<TextBox>(pages, "WorkspaceFileText");
        Require(preview is { IsVisible: true, Text: "An offline file preview" },
            "The workspace should display the selected local file.");
        CloseWorkspaceTab(window);
        await CheckBrowserWorkspaceAsync(window, composer, toggle!, directory);
        composer.Clear();
    }

    private static async Task CheckBrowserWorkspaceAsync(Window window, TextBox composer, Button toggle, string directory)
    {
        try { _ = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException)
        {
            Console.WriteLine("Browser workspace runtime check skipped because WebView2 is absent.");
            return;
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
        using var stop = new CancellationTokenSource();
        var server = ServePagesAsync();
        try
        {
            Click(toggle);
            window.UpdateLayout();
            var pages = Find<FrameworkElement>(window, "WorkspacePages");
            var launcher = Descendant<TextBox>(pages, "WorkspaceInput")!;
            launcher.Text = address;
            var newTabOptions = Descendant<Button>(pages, "StartBrowserOptionsButton");
            Require(Descendant<Button>(pages, "OpenExtensionsButton") is { IsVisible: true },
                "New tab should expose the Extensions toolbar button.");
            Require(newTabOptions is { IsVisible: true, ContextMenu: not null } &&
                    Descendant<Button>(pages, "ComposerVisibilityButton") is null,
                "New tab should have a browser options button in place of S/H.");
            var newTabMenu = newTabOptions!.ContextMenu!;
            Require(newTabMenu.Items.OfType<MenuItem>().Select(item => item.Header).Take(3)
                    .SequenceEqual(new[] { "History", "Bookmarks", "Extensions…" }),
                "The New tab browser menu should offer History, Bookmarks, and Extensions.");
            SelectStartOption("Hide composer");
            Require(!composer.IsVisible && composer.Text == "Keep this draft" && launcher.Text == address,
                "New tab should hide the composer without changing the draft or address.");
            SelectStartOption("Show composer");
            Require(composer.IsVisible && composer.Text == "Keep this draft",
                "New tab should restore the composer and its draft.");
            SelectStartOption("Hide composer");
            PressEnter(launcher);
            await UntilAsync(() => Descendant<Button>(pages, "UseInChatButton") is { IsEnabled: true },
                () => $"Browser fixture did not load. {Descendant<TextBlock>(pages, "BrowserStatus")?.Text}");
            var use = Descendant<Button>(pages, "UseInChatButton")!;
            Require(!composer.IsVisible, "Opening a URL in the same tab should keep the composer hidden.");
            Require(Equals(use.Content, "Ask Arcanum"), "Browser tabs should offer Ask Arcanum.");
            var options = Descendant<Button>(pages, "BrowserOptionsButton");

            void SelectStartOption(string label)
            {
                Click(newTabOptions);
                var item = newTabMenu.Items.OfType<MenuItem>().SingleOrDefault(option => Equals(option.Header, label));
                Require(newTabMenu.IsOpen && item is { IsEnabled: true }, $"The New tab menu should open and offer {label}.");
                newTabMenu.IsOpen = false;
                item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            }

            Require(options?.ContextMenu is not null, "Browser tabs should have an options menu.");
            Click(options!);
            var menu = options!.ContextMenu;
            Require(menu.Items.OfType<MenuItem>().SingleOrDefault(item => item.Name == "InstallChromeStoreExtensionItem")
                    is { Visibility: Visibility.Collapsed },
                "Install from Chrome Web Store should be available only on an official listing.");
            Require(menu.IsOpen && menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Find in page")) &&
                    menu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Take a screenshot…")),
                "Browser options should open and offer Find in page and Take a screenshot.");
            menu.IsOpen = false;
            var webView = Descendant<WebView2>(pages, "WebPage")!;
            var pageTab = Descendant<BrowserTabView>(pages, "")!;
            Require(await pageTab.ReadPageAsync() is null && !webView.CoreWebView2.Settings.AreDevToolsEnabled,
                "A browser tab should start without page reading or DevTools.");
            await CheckBrowserSelectionMenuAsync(webView.CoreWebView2);
            CheckBrowserTranslationDialog(window);
            pageTab.SetAccess(allowModel: true, allowDevTools: true);
            Require(await pageTab.ReadPageAsync() is { } page && page.Text.Contains("Unselected fixture content", StringComparison.Ordinal)
                    && webView.CoreWebView2.Settings.AreDevToolsEnabled,
                "Browser access should read visible page text and separately enable the DevTools UI.");
            pageTab.SetAccess(allowModel: false, allowDevTools: false);
            Require(await pageTab.ReadPageAsync() is null && !webView.CoreWebView2.Settings.AreDevToolsEnabled,
                "Revoking browser and DevTools access should affect the open tab.");
            SelectOption("Zoom in");
            await UntilAsync(() => Math.Abs(webView.ZoomFactor - 1.1) < 0.001, () => "Zoom in should zoom just the web view.");
            SelectOption("Zoom out");
            await UntilAsync(() => Math.Abs(webView.ZoomFactor - 1) < 0.001, () => "Zoom out should reduce page zoom.");
            SelectOption("Zoom out");
            await UntilAsync(() => Math.Abs(webView.ZoomFactor - 0.9) < 0.001, () => "Zoom out should reach 90%.");
            SelectOption("Reset zoom (90% → 100%)");
            await UntilAsync(() => Math.Abs(webView.ZoomFactor - 1) < 0.001, () => "Reset zoom should restore 100%.");
            using (var screenshot = new MemoryStream())
            {
                var browserTab = Descendant<BrowserTabView>(pages, "")!;
                await browserTab.CaptureScreenshotAsync(screenshot);
                screenshot.Position = 0;
                var frame = BitmapDecoder.Create(screenshot, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                Require(frame.PixelWidth > 0 && frame.PixelHeight > 0, "A page screenshot should contain a valid image.");
            }
            var tabs = Find<ListBox>(window, "WorkspaceTabs");
            await UntilAsync(() => (tabs.SelectedItem as ListBoxItem)?.ToolTip as string == "Fixture source",
                () => "The browser tab should show the page title.");
            SelectOption("Show composer");
            Require(composer.IsVisible, "The browser menu should restore the composer hidden from New tab.");
            SelectOption("Hide composer");
            Require(!composer.IsVisible && composer.Text == "Keep this draft", "Hiding the composer should preserve the draft.");
            Click(use);
            await UntilAsync(() => composer.Text.Contains("> Selected fixture excerpt", StringComparison.Ordinal),
                () => $"Ask Arcanum did not add the selected excerpt. {Descendant<TextBlock>(pages, "BrowserStatus")?.Text}");
            Require(composer.IsVisible && composer.Text.StartsWith("Keep this draft", StringComparison.Ordinal) &&
                    composer.Text.Contains($"Source: Fixture source\n{address}", StringComparison.Ordinal) &&
                    !composer.Text.Contains("Unselected fixture content", StringComparison.Ordinal),
                "Capturing a web excerpt should preserve the draft and include only the selected content with its source.");

            var url = Descendant<TextBox>(pages, "AddressBox")!;
            Require(Descendant<Button>(pages, "NavigateButton") is null, "The browser address bar should navigate with Enter.");
            var secondAddress = address + "second?test=fixture#section";
            url.Text = secondAddress;
            PressEnter(url);
            await UntilAsync(() => (tabs.SelectedItem as ListBoxItem)?.ToolTip as string == "Second fixture page",
                () => "The browser address bar did not navigate.");
            await UntilAsync(() => new BrowserAddressHistory(directory).Suggest(address).Any(uri => uri.AbsoluteUri == address + "second"),
                () => "Successful WebView navigation should feed the local address suggestions.");
            var width = window.Width;
            window.Width = window.MinWidth;
            window.UpdateLayout();
            var close = Descendant<Button>((ListBoxItem)tabs.SelectedItem, "WorkspaceTabCloseButton")!;
            var closeRight = close.TranslatePoint(new Point(close.ActualWidth, 0), tabs).X;
            Require(closeRight <= tabs.ActualWidth + 1,
                "The active tab's close button should fit at the minimum window width.");
            window.Width = width;
            Click(Descendant<Button>(pages, "BackButton")!);
            await UntilAsync(() => (tabs.SelectedItem as ListBoxItem)?.ToolTip as string == "Fixture source",
                () => "The browser could not return to its first page.");
            Click(toggle);
            Click(toggle);
            Require(url.Text == address && url.IsVisible, "Hiding the workspace should keep the browser page open.");
            Click(Find<Button>(window, "WorkspaceFullViewButton"));
            Require(composer.IsVisible && !Find<FrameworkElement>(window, "TranscriptSurface").IsVisible,
                "Full view should keep the composer available.");
            SelectOption("Hide composer");
            Require(!composer.IsVisible, "The composer should be able to hide in full view.");
            SelectOption("Show composer");
            Require(composer.IsVisible, "The browser menu should restore the composer in full view.");
            Click(Find<Button>(window, "WorkspaceFullViewButton"));
            await BrowserMediaChecks.RunAsync(pageTab, webView.CoreWebView2!);

            var bookmark = Descendant<Button>(pages, "BookmarkPageButton")!;
            Require(bookmark is { IsEnabled: true, Content: "☆" }, "The browser toolbar should offer a bookmark button.");
            Require(Descendant<Button>(pages, "OpenExtensionsButton") is { IsVisible: true },
                "A loaded browser tab should expose the Extensions toolbar button.");
            Click(bookmark);
            Require(Equals(bookmark.Content, "★"), "Saving a bookmark should update the toolbar star.");
            UseLibraryDialog("History", dialog =>
            {
                var entries = Find<ListBox>(dialog, "Pages");
                var second = entries.Items.OfType<BrowserLibraryEntry>().Single(entry => entry.Address == secondAddress);
                Find<TextBox>(dialog, "FilterBox").Text = "Second fixture";
                Require(entries.Items.Count == 1 && Equals(entries.SelectedItem, second),
                    "History should filter by page title and preserve the full address.");
                Click(Find<Button>(dialog, "OpenButton"));
            });
            await UntilAsync(() => url.Text == secondAddress && bookmark.IsEnabled && Equals(bookmark.Content, "☆"),
                () => "The history entry did not reopen the exact visited page or update its bookmark state.");
            UseLibraryDialog("Bookmarks", dialog =>
            {
                var entries = Find<ListBox>(dialog, "Pages");
                Require(entries.Items.OfType<BrowserLibraryEntry>().Single().Address == address,
                    "The bookmarks list should show the page saved from the toolbar.");
                Click(Find<Button>(dialog, "OpenButton"));
            });
            await UntilAsync(() => url.Text == address && Equals(bookmark.Content, "★"),
                () => "Picking a bookmark should reopen its page.");
            UseLibraryDialog("Bookmarks", dialog =>
            {
                Click(Find<Button>(dialog, "RemoveButton"));
                Require(Find<ListBox>(dialog, "Pages").Items.Count == 0 && Equals(bookmark.Content, "☆"),
                    "Removing a bookmark from the list should refresh the toolbar.");
            });
            var duckDuckGoStatus = Find<TextBlock>(window, "DuckDuckGoExtensionStatus");
            var uBlockStatus = Find<TextBlock>(window, "UBlockExtensionStatus");
            Require(window.FindName("LoadBrowserExtensionButton") is Button,
                "Browser settings should offer installation from an extension folder.");
            await UntilAsync(() => duckDuckGoStatus.Text.Length > 0 && uBlockStatus.Text.Length > 0,
                () => Find<TextBlock>(window, "ExtensionOperationStatus").Text);
            if (duckDuckGoStatus.Text == "Available to install" && uBlockStatus.Text == "Available to install")
                await CheckBrowserExtensionsAsync(window, webView.CoreWebView2!, directory);
            else
                Console.WriteLine("Extension package check skipped because the bundles are missing. Run Prepare-BrowserExtensions.ps1.");
            await CheckLocalBrowserExtensionAsync((MainWindow)window, webView.CoreWebView2!, directory);
            if (Environment.GetEnvironmentVariable("ARCANUM_VERIFY_CHROME_STORE") == "1")
            {
                await CheckChromeStoreInstallAsync("enhancer-for-youtube", "ponfpcnoihfmfllpaingbgckeeldkhle",
                    "Enhancer for YouTube", "#efyt-control-bar, .ytp-efyt-button");
                await CheckChromeStoreInstallAsync("return-youtube-dislike", "gebbhagfogifgggkldgodflihgfeippi",
                    "Return YouTube Dislike", "[data-ryd-video-id], .ryd-tooltip");
            }

            var cookies = webView.CoreWebView2.CookieManager;
            var cookie = cookies.CreateCookie("localchat_fixture", "owned-test-cookie", new Uri(address).Host, "/");
            cookies.AddOrUpdateCookie(cookie);
            Require((await cookies.GetCookiesAsync(address)).Any(item => item.Name == "localchat_fixture"),
                "A cookie must exist before the browser cleanup check.");
            SelectOption("Extensions…");
            Require(Find<FrameworkElement>(window, "BrowserSettingsView").IsVisible,
                "The browser extensions menu should open the Browser settings page.");
            _ = window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var prompt = Application.Current.Windows.OfType<MessagePrompt>().Single();
                var buttons = Find<StackPanel>(prompt, "Actions");
                Click(buttons.Children.OfType<Button>().Single(button => Equals(button.Content, "_OK")));
            }));
            Click(Find<Button>(window, "ClearBrowserDataButton"));
            await UntilAsync(() => Find<TextBlock>(window, "BrowserDataStatus").Text == "Selected browsing data cleared.",
                () => Find<TextBlock>(window, "BrowserDataStatus").Text);
            Require((await cookies.GetCookiesAsync(address)).All(item => item.Name != "localchat_fixture"),
                "Clearing browser data from Settings should remove cookies from the shared browser profile.");
            Click(Find<Button>(window, "HomeButton"));
            CloseWorkspaceTab(window);
            Console.WriteLine("Browser workspace passed local navigation, Back, Ask Arcanum, browser options, zoom, screenshot capture, and composer visibility.");

            void SelectOption(string label)
            {
                Click(options!);
                var item = menu.Items.OfType<MenuItem>().SingleOrDefault(x => Equals(x.Header, label));
                Require(item is { IsEnabled: true }, $"The Browser options menu should offer {label}.");
                menu.IsOpen = false;
                item!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            }

            async Task CheckChromeStoreInstallAsync(string slug, string id, string extensionName, string pageMarker)
            {
                var listing = $"https://chromewebstore.google.com/detail/{slug}/{id}";
                var browser = webView.CoreWebView2!;
                var browserStatus = Descendant<TextBlock>(pages, "BrowserStatus")!;
                browser.Navigate(listing);
                await UntilAsync(() => pageTab.ChromeStoreListingId == id && use.IsEnabled,
                    () => $"The actual Chrome Web Store listing did not open. {browserStatus.Text}");
                var command = menu.Items.OfType<MenuItem>().Single(item => item.Name == "InstallChromeStoreExtensionItem");
                string? confirmation = null;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var accept = AcceptVerifiedInstallAsync();
                try
                {
                    SelectOption("Install from Chrome Web Store…");
                    Require(command.Visibility == Visibility.Visible, "Store installation should be exposed on an official listing.");
                    await accept;
                    await UntilAsync(() => browserStatus.Text.StartsWith("Installed ", StringComparison.Ordinal),
                        () => browserStatus.Text);
                    Require(confirmation?.Contains("Chrome Web Store (verified)", StringComparison.Ordinal) == true,
                        "The install confirmation should disclose the verified source.");
                    var installed = (await browser.Profile.GetBrowserExtensionsAsync()).SingleOrDefault(extension => extension.Id == id);
                    Require(installed is { IsEnabled: true },
                        "The real signed extension should be installed under the original listing ID.");
                    Require(installed!.Name.Contains(extensionName, StringComparison.OrdinalIgnoreCase),
                        $"The extension name should match {extensionName}.");
                    if (Environment.GetEnvironmentVariable("ARCANUM_VERIFY_YOUTUBE_EXTENSIONS") == "1")
                        await CheckYouTubePageAsync(browser, extensionName, pageMarker);
                    var root = Path.Combine(directory, "BrowserExtensions", "ChromeWebStore");
                    var receipt = Path.Combine(directory, "BrowserExtensions", "local", id);
                    var activeFolder = Path.Combine(root, File.ReadAllText(receipt));
                    if (slug == "enhancer-for-youtube")
                        await CheckEnhancerOptionsAsync(installed!.Name, id);
                    if (slug == "return-youtube-dislike")
                    {
                        var legacyFolder = Path.Combine(root, id);
                        var fixture = Path.Combine(directory, "old-store-package-fixture");
                        CopyFixtureFiles(activeFolder, fixture);
                        var manifestPath = Path.Combine(fixture, "manifest.json");
                        var version = BrowserExtensionManifest.Read(fixture).Version;
                        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
                        manifest["version"] = "0.0.0.1";
                        File.WriteAllText(manifestPath, manifest.ToJsonString());
                        await RemoveStoreExtensionAsync(installed!.Name, activeFolder);
                        Directory.Move(fixture, legacyFolder);
                        var legacy = await browser.Profile.AddBrowserExtensionAsync(legacyFolder);
                        Require(legacy.Id == id, "The older store fixture should keep the original listing ID.");
                        await legacy.EnableAsync(false);
                        File.WriteAllText(receipt, id);

                        await ((MainWindow)window).CheckChromeStoreUpdatesAsync(manual: false);
                        Require(Directory.Exists(legacyFolder) && File.ReadAllText(receipt) == id &&
                                (await browser.Profile.GetBrowserExtensionsAsync()).Single(extension => extension.Id == id)
                                    is { IsEnabled: false },
                            "Automatic updates should defer while an extension is disabled.");
                        await legacy.EnableAsync(true);
                        await ((MainWindow)window).CheckChromeStoreUpdatesAsync(manual: false);
                        activeFolder = Path.Combine(root, File.ReadAllText(receipt));
                        Require(!Directory.Exists(legacyFolder) && BrowserExtensionManifest.Read(activeFolder).Version == version,
                            "Automatic updates should replace the legacy store package with the real signed newer version.");
                        Require((await browser.Profile.GetBrowserExtensionsAsync()).Single(extension => extension.Id == id)
                                is { IsEnabled: true },
                            "The updated extension should remain enabled.");
                        Console.WriteLine($"{extensionName} deferred updating while disabled and automatically updated a seeded older version to {version} once enabled.");
                    }
                    await RemoveStoreExtensionAsync(installed!.Name, activeFolder);
                }
                finally { timeout.Cancel(); }
                browser.Navigate(address);
                await UntilAsync(() => url.Text == address && use.IsEnabled, () => "The browser did not return to the local fixture.");
                Console.WriteLine($"{extensionName} downloaded, verified, installed under its listing ID, and removed.");

                async Task AcceptVerifiedInstallAsync()
                {
                    while (!timeout.IsCancellationRequested)
                    {
                        if (Application.Current.Windows.OfType<MessagePrompt>()
                            .FirstOrDefault(prompt => prompt.Title == "Install browser extension" && prompt.IsVisible) is { } prompt)
                        {
                            confirmation = Find<TextBlock>(prompt, "PromptMessage").Text;
                            var actions = Find<StackPanel>(prompt, "Actions");
                            Click(actions.Children.OfType<Button>().Single(button => Equals(button.Content, "_OK")));
                            return;
                        }
                        if (browserStatus.Text.StartsWith("Couldn’t install", StringComparison.Ordinal))
                            throw new InvalidOperationException(browserStatus.Text);
                        await Task.Delay(100);
                    }
                    throw new InvalidOperationException($"The store install prompt did not open. {browserStatus.Text}");
                }

                async Task RemoveStoreExtensionAsync(string name, string packageFolder)
                {
                    SelectOption("Extensions…");
                    var load = Find<Button>(window, "LoadBrowserExtensionButton");
                    await UntilAsync(() => load.IsEnabled, () => "Store extension settings did not load.");
                    var remove = Find<StackPanel>(window, "LocalBrowserExtensions").Children.OfType<Border>()
                        .SelectMany(card => ((StackPanel)card.Child).Children.OfType<WrapPanel>())
                        .SelectMany(row => row.Children.OfType<Button>())
                        .Single(button => AutomationProperties.GetName(button) == $"Remove {name}");
                    Click(remove);
                    await UntilAsync(() => load.IsEnabled, () => "The store extension removal did not finish.");
                    Require(!(await browser.Profile.GetBrowserExtensionsAsync()).Any(extension => extension.Id == id) &&
                            !Directory.Exists(packageFolder),
                        "Removing an imported store extension should also remove its managed unpacked files.");
                    Click(Find<Button>(window, "HomeButton"));
                }
            }

            async Task CheckEnhancerOptionsAsync(string name, string id)
            {
                var toolbar = VisibleExtensionToolbar(window);
                await SetToolbarPinAsync(toolbar, name, pinned: true);
                var optionsButton = ToolbarShortcut(toolbar, $"Options for {name}");
                Require(optionsButton is not null, "A pinned Enhancer shortcut should open its dedicated options page.");
                var finish = InspectOptionsAsync();
                Click(optionsButton!);
                await finish;

                async Task InspectOptionsAsync()
                {
                    await Task.Yield();
                    var dialog = Application.Current.Windows.OfType<BrowserExtensionOptionsDialog>().SingleOrDefault();
                    Require(dialog is not null, "Clicking the extension's Options button should open an options window.");
                    try
                    {
                        var web = Find<WebView2>(dialog!, "OptionsPage");
                        var source = $"chrome-extension://{id}/html/options.html";
                        await UntilAsync(() => web.CoreWebView2?.Source == source &&
                            web.CoreWebView2.DocumentTitle.Contains("Enhancer", StringComparison.OrdinalIgnoreCase) &&
                            Find<TextBlock>(dialog!, "OptionsStatus").Text.Length == 0,
                            () => "Enhancer options did not load under its extension origin.");
                        Require(await web.CoreWebView2.ExecuteScriptAsync("document.querySelectorAll('input').length > 0") == "true",
                            "Enhancer options should render its controls.");
                        var outside = new Uri("https://example.com/");
                        Require(!dialog!.AllowsTopLevelNavigation(outside) &&
                                !dialog.AllowsTopLevelNavigation(new Uri($"chrome-extension://{id}/unlisted.html")),
                            "The options navigation policy should reject both web origins and undeclared extension pages.");
                        var requested = new TaskCompletionSource<bool>();
                        web.CoreWebView2.NavigationStarting += (_, args) =>
                        {
                            if (args.Uri == outside.AbsoluteUri)
                                requested.TrySetResult(args.Cancel);
                        };
                        web.CoreWebView2.Navigate(outside.AbsoluteUri);
                        // Some runtimes block a web URL in this host before raising NavigationStarting.
                        if (await Task.WhenAny(requested.Task, Task.Delay(1000)) == requested.Task)
                            Require(await requested.Task, "An off-origin navigation reaching the host should be canceled.");
                        Require(web.CoreWebView2.Source == source &&
                                await web.CoreWebView2.ExecuteScriptAsync("document.querySelectorAll('input').length > 0") == "true",
                            "Options windows should retain the original controls and extension origin.");
                        Console.WriteLine("Enhancer’s official options page rendered with a scoped extension origin.");
                    }
                    finally { dialog!.Close(); }
                }
            }

            static void CopyFixtureFiles(string source, string destination)
            {
                Directory.CreateDirectory(destination);
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(destination, Path.GetRelativePath(source, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target);
                }
            }

            async Task CheckYouTubePageAsync(CoreWebView2 browser, string extensionName, string pageMarker)
            {
                browser.Navigate("https://www.youtube.com/watch?v=aqz-KE-bpKQ");
                await UntilAsync(() => Uri.TryCreate(browser.Source, UriKind.Absolute, out var source) &&
                    source.Host == "www.youtube.com" && source.AbsolutePath == "/watch" && use.IsEnabled,
                    () => $"The public YouTube watch page did not load. {Descendant<TextBlock>(pages, "BrowserStatus")?.Text}");
                var selector = JsonSerializer.Serialize(pageMarker);
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (DateTime.UtcNow < deadline)
                {
                    if (await browser.ExecuteScriptAsync($"Boolean(document.querySelector({selector}))") == "true")
                    {
                        Console.WriteLine($"{extensionName} rendered its controls on a public YouTube watch page.");
                        return;
                    }
                    await Task.Delay(250);
                }
                throw new InvalidOperationException($"{extensionName} did not render its expected controls on the public YouTube watch page.");
            }

            void UseLibraryDialog(string label, Action<BrowserLibraryDialog> useDialog)
            {
                Exception? error = null;
                var opened = false;
                _ = window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var dialog = Application.Current.Windows.OfType<BrowserLibraryDialog>().SingleOrDefault();
                    if (dialog is null)
                        return;
                    opened = true;
                    try { useDialog(dialog); }
                    catch (Exception e) { error = e; }
                    finally
                    {
                        if (dialog.IsVisible)
                            dialog.Close();
                    }
                }));
                SelectOption(label);
                Require(opened && error is null, $"The {label} dialog did not work as expected. {error}");
            }
        }
        finally
        {
            await stop.CancelAsync();
            await server;
        }

        async Task ServePagesAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    var request = await reader.ReadLineAsync(stop.Token).ConfigureAwait(false);
                    string? line;
                    do { line = await reader.ReadLineAsync(stop.Token).ConfigureAwait(false); }
                    while (!string.IsNullOrEmpty(line));
                    if (request is null)
                        continue;
                    var title = request.StartsWith("GET /second", StringComparison.Ordinal) ? "Second fixture page" : "Fixture source";
                    var body = Encoding.UTF8.GetBytes($"""
                        <!doctype html><title>{title}</title><p id="excerpt">Selected fixture excerpt</p>
                        <p>Unselected fixture content</p>
                        <script>
                        const range = document.createRange();
                        range.selectNodeContents(document.getElementById("excerpt"));
                        getSelection().addRange(range);
                        </script>
                        """);
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=UTF-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, stop.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task CheckBrowserSelectionMenuAsync(CoreWebView2 browser)
    {
        var completion = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        void ObserveMenu(object? sender, CoreWebView2ContextMenuRequestedEventArgs args)
        {
            args.Handled = true;
            if (args.ContextMenuTarget.HasSelection)
                completion.TrySetResult(args.MenuItems.Select(item => item.Label).ToArray());
        }

        browser.ContextMenuRequested += ObserveMenu;
        try
        {
            var points = await browser.ExecuteScriptAsync("""
                (() => {
                    const rect = window.getSelection().getRangeAt(0).getBoundingClientRect();
                    return [rect.left + 5, rect.top + rect.height / 2];
                })()
                """);
            var position = JsonSerializer.Deserialize<double[]>(points)!;
            foreach (var type in new[] { "mousePressed", "mouseReleased" })
            {
                await browser.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type, x = position[0], y = position[1], button = "right", clickCount = 1 }));
            }
            var items = await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(items.Contains("Copy as plain text") && items.Contains("Read selection aloud") &&
                    items.Contains("Translate selection…"),
                "The page selection menu should support plain copy, speech, and translation.");
        }
        finally { browser.ContextMenuRequested -= ObserveMenu; }
    }

    private static void CheckBrowserTranslationDialog(Window owner)
    {
        const string source = "Selected fixture excerpt";
        const string translated = "Passage sélectionné";
        var dialog = new BrowserTranslationDialog(owner, source, (text, language, _) =>
        {
            Require(text == source && language == "French", "Translation should receive only the source selection and chosen language.");
            return Task.FromResult(translated);
        });
        Exception? failure = null;
        _ = owner.Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                Find<ComboBox>(dialog, "TargetLanguage").SelectedItem = "French";
                Click(Find<Button>(dialog, "Translate"));
                Require(Find<TextBox>(dialog, "TranslatedText").Text == translated &&
                        Find<Button>(dialog, "CopyTranslation").IsEnabled,
                    "The translation should appear as copyable text in the dialog.");
            }
            catch (Exception error) { failure = error; }
            finally { dialog.Close(); }
        }));
        dialog.ShowDialog();
        if (failure is not null)
            throw new InvalidOperationException("The translation dialog did not complete.", failure);
    }

    private static async Task CheckLocalBrowserExtensionAsync(MainWindow window, CoreWebView2 browser, string directory)
    {
        const string name = "Arcanum extension fixture";
        var folder = Directory.CreateDirectory(Path.Combine(directory, "extension-fixture")).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), """
            {
              "manifest_version": 3,
              "name": "Arcanum extension fixture",
              "version": "1.0",
              "content_scripts": [{ "matches": ["http://127.0.0.1/*"], "js": ["fixture.js"] }]
            }
            """);
        File.WriteAllText(Path.Combine(folder, "fixture.js"), "document.documentElement.dataset.arcanumExtension = 'running';");
        var layoutExtension = Directory.CreateDirectory(Path.Combine(directory, "layout-extension-fixture")).FullName;
        File.WriteAllText(Path.Combine(layoutExtension, "manifest.json"), """
            {
              "manifest_version": 3,
              "name": "Layout fixture",
              "version": "1.0",
              "chrome_url_overrides": { "newtab": "page.html" }
            }
            """);

        OpenProfileMenuItem(window, "Settings");
        Click(Find<Button>(window, "BrowserSettingsButton"));
        var load = Find<Button>(window, "LoadBrowserExtensionButton");
        var status = Find<TextBlock>(window, "ExtensionOperationStatus");
        var cards = Find<StackPanel>(window, "LocalBrowserExtensions");
        await UntilAsync(() => load.IsEnabled, () => status.Text);
        await window.InstallBrowserExtensionAsync(layoutExtension);
        Require(status.Text.Contains("browser layout", StringComparison.Ordinal) &&
                !(await browser.Profile.GetBrowserExtensionsAsync()).Any(extension => extension.Name == "Layout fixture"),
            "A browser layout override should be rejected before installation.");
        await window.InstallBrowserExtensionAsync(folder);
        var installed = (await browser.Profile.GetBrowserExtensionsAsync()).SingleOrDefault(extension => extension.Name == name);
        Require(installed is { IsEnabled: true },
            $"The local extension should be enabled on the shared browser profile. {status.Text}");
        Click(Find<Button>(window, "HomeButton"));
        browser.Reload();
        var ran = false;
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!ran && DateTime.UtcNow < until)
        {
            ran = await browser.ExecuteScriptAsync("document.documentElement.dataset.arcanumExtension") == "\"running\"";
            if (!ran)
                await Task.Delay(100);
        }
        Require(ran, "An installed content script should run on an ordinary browser tab.");

        var toolbar = VisibleExtensionToolbar(window);
        await SetToolbarPinAsync(toolbar, name, pinned: true);
        Require(ToolbarShortcut(toolbar, $"Manage {name}") is not null &&
                SavedPins().Single() == installed!.Id, "Pinning should add a shortcut and persist the installed extension ID.");
        Click(Find<Button>(window, "NewWorkspaceTabButton"));
        await UntilAsync(() => FindVisibleExtensionToolbar(window) is { } fresh &&
                fresh != toolbar && ToolbarShortcut(fresh, $"Manage {name}") is not null,
            () => "A fresh New tab did not inherit the extension pin.");
        await SetToolbarPinAsync(VisibleExtensionToolbar(window), name, pinned: false);
        CloseWorkspaceTab(window);
        Require(ToolbarShortcut(toolbar, $"Manage {name}") is null && SavedPins().Length == 0,
            "Unpinning in New tab should update the existing tab and persisted preferences.");
        await SetToolbarPinAsync(toolbar, name, pinned: true);
        Click(ToolbarShortcut(toolbar, $"Manage {name}")!);
        Require(Find<FrameworkElement>(window, "BrowserSettingsView").IsVisible,
            "A shortcut without dedicated Options should open Browser settings.");
        await UntilAsync(() => load.IsEnabled, () => status.Text);
        Click(FindCommand("Disable"));
        await UntilAsync(() => load.IsEnabled && cards.Children.OfType<Border>()
                .SelectMany(card => ((StackPanel)card.Child).Children.OfType<WrapPanel>())
                .SelectMany(row => row.Children.OfType<Button>())
                .Any(button => AutomationProperties.GetName(button) == $"Enable {name}"),
            () => status.Text);
        Require((await browser.Profile.GetBrowserExtensionsAsync()).Any(extension => extension.Name == name && !extension.IsEnabled),
            "The installed extension should be disableable in Settings.");
        Click(FindCommand("Remove"));
        await UntilAsync(() => load.IsEnabled, () => status.Text);
        var remaining = await browser.Profile.GetBrowserExtensionsAsync();
        Require(!remaining.Any(extension => extension.Name == name) && cards.Children.Count == 0 && SavedPins().Length == 0,
            $"Removing the extension should clear the browser profile and its card. Remaining: {string.Join(", ", remaining.Select(extension => extension.Name))}. Cards: {cards.Children.Count}. {status.Text}");
        Click(Find<Button>(window, "HomeButton"));
        Console.WriteLine("Local browser extensions passed install, pin, cross-tab pin synchronization, persistence, disable, and removal.");

        string[] SavedPins()
        {
            using var preferences = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "preferences.json")));
            return preferences.RootElement.GetProperty("Desktop").GetProperty("PinnedBrowserExtensions")
                .EnumerateArray().Select(pin => pin.GetString()!).ToArray();
        }

        Button FindCommand(string label) => cards.Children.OfType<Border>().SelectMany(card =>
                ((StackPanel)card.Child).Children.OfType<WrapPanel>().SelectMany(row => row.Children.OfType<Button>()))
            .Single(button => AutomationProperties.GetName(button) == $"{label} {name}");
    }

    private static BrowserExtensionToolbar VisibleExtensionToolbar(Window window) =>
        FindVisibleExtensionToolbar(window) ?? throw new InvalidOperationException("No browser toolbar is visible.");

    private static BrowserExtensionToolbar? FindVisibleExtensionToolbar(Window window) =>
        Find<Grid>(window, "WorkspacePages").Children.OfType<FrameworkElement>()
            .Where(page => page.IsVisible)
            .Select(page => Descendant<BrowserExtensionToolbar>(page, "ExtensionToolbar"))
            .OfType<BrowserExtensionToolbar>().SingleOrDefault();

    private static Button? ToolbarShortcut(BrowserExtensionToolbar toolbar, string label) =>
        toolbar.PinnedExtensions.Children.OfType<Button>()
            .SingleOrDefault(button => AutomationProperties.GetName(button) == label);

    private static async Task SetToolbarPinAsync(BrowserExtensionToolbar toolbar, string name, bool pinned)
    {
        Click(toolbar.OpenExtensionsButton);
        Require(toolbar.ExtensionsPopup.IsOpen, "The puzzle-piece button should open the extensions list.");
        var label = $"{(pinned ? "Pin" : "Unpin")} {name}";
        Button? command = null;
        await UntilAsync(() => (command = toolbar.ExtensionRows.Children.OfType<DockPanel>()
                .SelectMany(row => row.Children.OfType<Button>())
                .SingleOrDefault(button => AutomationProperties.GetName(button) == label)) is not null,
            () => $"The Extensions list does not offer {label}.");
        Click(command!);
        toolbar.ExtensionsPopup.IsOpen = false;
    }

    private static async Task CheckBrowserExtensionsAsync(Window window, CoreWebView2 browser, string directory)
    {
        const string page = "https://privacy-test-pages.site/privacy-protections/request-blocklist/";
        const string ddgProbe = "https://third-party.site/privacy-protections/request-blocklist/index.html?block=true";
        const string ubolProbe = "https://www.google-analytics.com/g/collect";
        var ddg = Find<Button>(window, "DuckDuckGoExtensionAction");
        var ubol = Find<Button>(window, "UBlockExtensionAction");
        var status = Find<TextBlock>(window, "ExtensionOperationStatus");
        var network = Environment.GetEnvironmentVariable("ARCANUM_VERIFY_EXTENSION_NETWORK") == "1";

        await CheckAllowedAsync();
        OpenBrowserSettings();
        await SetStateAsync(ddg, "Disable");
        var ddgId = File.ReadAllText(Path.Combine(directory, "BrowserExtensions", "duckduckgo.id"));
        await CheckBlockedAsync(ddgProbe, "DuckDuckGo");
        OpenBrowserSettings();
        await SetStateAsync(ddg, "Enable");
        await SetStateAsync(ubol, "Disable");
        await CheckBlockedAsync(ubolProbe, "uBlock Origin Lite");
        OpenBrowserSettings();
        await SetStateAsync(ddg, "Disable");
        var ubolId = File.ReadAllText(Path.Combine(directory, "BrowserExtensions", "ubol.id"));
        Require((await browser.Profile.GetBrowserExtensionsAsync()).Count(extension => extension.IsEnabled &&
                    (extension.Id == ddgId || extension.Id == ubolId)) == 2,
            "Both extensions should be enabled in the same profile that serves normal tabs.");
        await CheckBlockedAsync(ddgProbe, "DuckDuckGo with both enabled");
        await CheckBlockedAsync(ubolProbe, "uBlock Origin Lite with both enabled");
        OpenBrowserSettings();
        var removeDuckDuckGo = Find<Button>(window, "DuckDuckGoExtensionRemove");
        await UntilAsync(() => removeDuckDuckGo.IsEnabled, () => status.Text);
        Click(removeDuckDuckGo);
        await UntilAsync(() => ddg.IsEnabled && Equals(ddg.Content, "Install"), () => status.Text);
        Click(Find<Button>(window, "UBlockExtensionRemove"));
        await UntilAsync(() => ubol.IsEnabled && Equals(ubol.Content, "Install"), () => status.Text);
        Require((await browser.Profile.GetBrowserExtensionsAsync()).All(extension =>
            extension.Id != ddgId && extension.Id != ubolId), "Removing both extensions should clear them from the browser profile.");
        await CheckAllowedAsync();
        Click(Find<Button>(window, "HomeButton"));
        Console.WriteLine("Browser extensions passed install, disable, enable, and removal in the workspace profile.");
        if (network)
            Console.WriteLine("Both extensions blocked their test requests individually and with both extensions enabled.");

        void OpenBrowserSettings()
        {
            OpenProfileMenuItem(window, "Settings");
            Click(Find<Button>(window, "BrowserSettingsButton"));
        }

        async Task SetStateAsync(Button action, string next)
        {
            await UntilAsync(() => action.IsEnabled, () => status.Text);
            Click(action);
            await UntilAsync(() => action.IsEnabled && Equals(action.Content, next),
                () => $"{action.Name} did not become {next}. {status.Text}");
        }

        async Task CheckBlockedAsync(string probe, string extension)
        {
            if (!network)
                return;
            // DuckDuckGo initializes its dynamic rules asynchronously.
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (await TrackerBlockedAsync(probe))
                    return;
                await Task.Delay(1000);
            }
            throw new InvalidOperationException($"{extension} should block {probe}.");
        }

        async Task CheckAllowedAsync()
        {
            if (network)
                Require(!await TrackerBlockedAsync(ddgProbe) && !await TrackerBlockedAsync(ubolProbe),
                    "The test requests should load with both extensions absent.");
        }

        async Task<bool> TrackerBlockedAsync(string probe)
        {
            Click(Find<Button>(window, "HomeButton"));
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args) => loaded.TrySetResult(args.IsSuccess);
            browser.NavigationCompleted += Completed;
            try
            {
                browser.Navigate(page);
                Require(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)), "The extension test page should load.");
                await browser.ExecuteScriptAsync($$"""
                    fetch({{JsonSerializer.Serialize(probe)}}, {
                        mode: "no-cors", credentials: "omit", referrerPolicy: "no-referrer", cache: "no-store"
                    }).then(() => document.title = "Allowed", () => document.title = "Blocked");
                    """);
                await UntilAsync(() => browser.DocumentTitle is "Allowed" or "Blocked",
                    () => $"The tracker probe did not finish. {browser.Source}");
                return browser.DocumentTitle == "Blocked";
            }
            finally
            {
                browser.NavigationCompleted -= Completed;
            }
        }
    }

    private static void CheckContextSelection(Window window)
    {
        var context = Find<Button>(window, "ContextButton");
        var viewAll = Find<Button>(window, "ViewAllContextButton");
        var list = Find<ItemsControl>(window, "ContextMessages");
        Click(context);
        Click(viewAll);
        var prompt = FirstPrompt();
        Require(prompt.IsChecked == true && list.Items.Count == 2, "Context should include both messages on a completed turn.");
        prompt.IsChecked = false;
        CloseWorkspaceTab(window);
        Click(context);
        Click(viewAll);
        prompt = FirstPrompt();
        Require(prompt.IsChecked == true, "Closing the inspector should discard unapplied choices.");
        prompt.IsChecked = false;
        Click(Find<Button>(window, "ApplyContextButton"));
        Click(context);
        Click(viewAll);
        Require(FirstPrompt().IsChecked == false, "Applied choices should be shown when reopening the inspector.");
        Click(Find<Button>(window, "NewChatButton"));
        Require(!list.IsVisible, "Switching chats should close the previous chat's inspector.");
        // The rest of the desktop check continues in the original chat.
        var history = Find<ListBox>(window, "History");
        history.SelectedIndex = 0;
        Click(context);
        Click(viewAll);
        Require(FirstPrompt().IsChecked == true, "Switching chats should reset the active context choices.");
        CloseWorkspaceTab(window);

        CheckBox FirstPrompt()
        {
            window.UpdateLayout();
            return Descendant<CheckBox>(list.ItemContainerGenerator.ContainerFromIndex(0), "") ??
                throw new InvalidOperationException("The first context message did not render a checkbox.");
        }
    }

    private static async Task CheckProjectContextAsync(string runtime, string directory, bool capture)
    {
        var store = new SqliteConversationStore(Path.Combine(directory, "context-scope.sqlite3"));
        var standalone = store.CreateConversation();
        var project = store.CreateProject(new("Field notes", "Use metric.", "Summary to carry forward.", "Use the reviewed units."));
        var chat = store.CreateConversation(project.Id);
        var original = store.BeginTurn(chat.Id, "Original seed for the project.", "fixture");
        store.SaveReply(original with { Text = "Original response", Status = ReplyStatus.Completed });
        var revised = store.BeginBranch(chat.Id, original.ParentId!.Value, "Revised seed for the project.", "fixture");
        store.SaveReply(revised with { Text = "Revised response", Status = ReplyStatus.Completed });

        var window = new MainWindow(store, runtime, Path.Combine(directory, "context-preferences.json"), 0);
        window.Show();
        try
        {
            var history = Find<ListBox>(window, "History");
            history.SelectedItem = history.Items.OfType<Conversation>().Single(item => item.Id == chat.Id);
            OpenContext();
            window.UpdateLayout();
            var memory = Find<CheckBox>(window, "UseMemory");
            Require(memory.IsVisible && memory.IsChecked == true &&
                    Find<TextBlock>(window, "MemoryText").Text == "Use the reviewed units.",
                "The inspector should show the active project's reviewed memory.");
            Require(ContextPrompt().StartsWith("You · Revised seed", StringComparison.Ordinal),
                "The inspector must show the active branch's prompt.");
            if (capture)
                CaptureLayout(window, Path.Combine(directory, "context-project.png"));
            memory.IsChecked = false;
            Click(Find<Button>(window, "ApplyContextButton"));
            OpenContext();
            Require(memory.IsChecked == false, "The applied project memory choice should reopen unchecked.");

            var search = Find<TextBox>(window, "HistorySearch");
            var results = Find<ListBox>(window, "HistoryMatches");
            search.Text = "Original seed";
            await UntilAsync(() => results.IsVisible && results.Items.OfType<ConversationSearchMatch>()
                    .Any(match => match.MessageId == original.ParentId),
                () => "The earlier branch should be available in Home search.");
            results.SelectedItem = results.Items.OfType<ConversationSearchMatch>()
                .Single(match => match.MessageId == original.ParentId);
            var inspector = Find<FrameworkElement>(window, "ContextInspector");
            Require(!inspector.IsVisible, "Opening a different branch should dismiss stale context.");
            OpenContext();
            Require(ContextPrompt().StartsWith("You · Original seed", StringComparison.Ordinal) && memory.IsChecked == true,
                "The earlier branch should open with its own messages and default context choices.");
            search.Clear();
            await UntilAsync(() => history.IsVisible, () => "Clearing search should show the conversation list.");
            history.SelectedItem = history.Items.OfType<Conversation>().Single(item => item.Id == standalone.Id);
            OpenContext();
            Require(!memory.IsVisible && Find<TextBlock>(window, "ContextScope").Text == "Standalone chat",
                "A standalone chat should not display project context.");
        }
        finally
        {
            await CloseAsync(window);
        }

        void OpenContext()
        {
            Click(Find<Button>(window, "ContextButton"));
            Click(Find<Button>(window, "ViewAllContextButton"));
        }

        string ContextPrompt()
        {
            window.UpdateLayout();
            var list = Find<ItemsControl>(window, "ContextMessages");
            var first = list.ItemContainerGenerator.ContainerFromIndex(0);
            var label = Descendant<CheckBox>(first, "")?.Content as TextBlock;
            return label?.Text ?? "";
        }
    }

    private static void CloseWorkspaceTab(Window window, ListBoxItem? tab = null)
    {
        window.UpdateLayout();
        tab ??= (ListBoxItem)Find<ListBox>(window, "WorkspaceTabs").SelectedItem;
        var button = Descendant<Button>(tab, "WorkspaceTabCloseButton") ??
            throw new InvalidOperationException("Each workspace tab should have its own close button.");
        Click(button);
    }

    private static void PressEnter(TextBox input) =>
        input.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(input), 0, Key.Enter)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        });

    private static T Find<T>(Window window, string name) where T : FrameworkElement => (T)window.FindName(name);

    private static int DrawnEmoji(TextBox editor, bool fullyVisible = false)
    {
        var adorners = AdornerLayer.GetAdornerLayer(editor)?.GetAdorners(editor);
        var bounds = new Rect(editor.RenderSize);
        return adorners?.Sum(adorner => CountImages(VisualTreeHelper.GetDrawing(adorner), bounds)) ?? 0;

        int CountImages(Drawing? drawing, Rect clip)
        {
            if (drawing is ImageDrawing image)
                return !fullyVisible || clip.Contains(image.Rect) ? 1 : 0;
            if (drawing is not DrawingGroup group)
                return 0;
            if (group.ClipGeometry is { } geometry)
                clip.Intersect(geometry.Bounds);
            return group.Children.Sum(child => CountImages(child, clip));
        }
    }

    internal static T? Descendant<T>(DependencyObject? root, string name) where T : FrameworkElement
    {
        if (root is null)
            return null;
        if (root is T element && element.Name == name)
            return element;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (Descendant<T>(VisualTreeHelper.GetChild(root, index), name) is { } match)
                return match;
        return null;
    }

    private static void CaptureLayout(Window window, string path)
    {
        window.UpdateLayout();
        CaptureElement(Find<FrameworkElement>(window, "WindowLayout"), path);
    }

    private static void CaptureElement(FrameworkElement layout, string path)
    {
        layout.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(layout.ActualWidth), (int)Math.Ceiling(layout.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(layout);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    private static void Click(Button button)
    {
        Require(button.IsEnabled, $"{button.Name} is disabled.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static async Task CheckDownloadCompletionAsync(string directory)
    {
        var data = Path.Combine(directory, "download-completion");
        Directory.CreateDirectory(data);
        var source = Path.Combine(data, "fixture.gguf");
        ModelLibraryChecks.WriteModel(source, 4096);
        var bytes = File.ReadAllBytes(source);
        using var transport = new ModelLibraryChecks.HubFixture(bytes);
        using var client = new HttpClient(transport);
        var hub = new HuggingFaceCatalog(client);
        var entries = await hub.ReadRepositoryAsync("Test/chat-GGUF", CancellationToken.None, exactFile: "chat-Q4_K_M.gguf");
        var queued = new ModelLibrary(data).QueueDownload(entries.Single().Remote!);
        var view = new ModelLibraryView();
        var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selectedForChat = false;
        var openedLibrary = false;
        view.Configure(data, () => registered.ToArray(), path => registered.Add(path), (_, _) => false, _ => false,
            _ => { selectedForChat = true; return Task.CompletedTask; }, () => source,
            openLibrary: () => openedLibrary = true, downloadClient: client);
        try
        {
            var tabs = (TabControl)view.FindName("ModelTabs");
            tabs.SelectedIndex = 2;
            Click((Button)view.FindName("ResumeTransfer"));
            await UntilAsync(() => openedLibrary || selectedForChat,
                () => ((TextBlock)view.FindName("LibraryStatus")).Text);
            Require(((TextBlock)view.FindName("CopyPercentage")).Text == "100%",
                "The completed transfer should have reported 100% of its bytes.");
            var models = (ListBox)view.FindName("ModelFiles");
            var row = models.SelectedItem;
            var selected = row is null ? null :
                System.ComponentModel.TypeDescriptor.GetProperties(row)["Model"]?.GetValue(row) as LocalModelFile;
            Require(openedLibrary && tabs.SelectedIndex == 0 && selected?.Path == queued.DestinationPath &&
                registered.Contains(queued.DestinationPath) && !selectedForChat,
                "A verified download should open the Library on the downloaded model without selecting it for chat.");
        }
        finally { await view.StopAsync(); }
        Console.WriteLine("Desktop download completion opened the Library without selecting a chat model.");
    }

    private static async Task CheckCatalogRefreshAsync(string directory)
    {
        using var fixture = new CatalogHubFixture();
        using var client = new HttpClient(fixture);
        var data = Path.Combine(directory, "catalog-refresh");
        var view = new ModelLibraryView();
        view.Configure(data, () => [], _ => true, (_, _) => true, _ => true,
            _ => Task.CompletedTask, () => null, new HuggingFaceCatalog(client));
        try
        {
            ((TabControl)view.FindName("ModelTabs")).SelectedIndex = 1;
            var list = (ListBox)view.FindName("CatalogFiles");
            var variants = (ComboBox)view.FindName("CatalogVariant");
            var order = (Button)view.FindName("CatalogOrder");
            var more = (Button)view.FindName("LoadMoreCatalog");
            var refresh = (Button)view.FindName("RefreshGguf");
            var fileType = (ComboBox)view.FindName("CatalogCompatibility");
            var download = (Button)view.FindName("DownloadModel");
            var status = (TextBlock)view.FindName("LibraryStatus");
            string? Key(object? row) => row is null ? null :
                System.ComponentModel.TypeDescriptor.GetProperties(row)["Key"]?.GetValue(row) as string;

            list.SelectedIndex = 1;
            Click(order);
            var selected = Key(list.SelectedItem);
            Click(more);
            await UntilAsync(() => fixture.PageRequested, () => "Load more did not fetch the catalog page.");
            Require(list.Items.Count == 7 && Key(list.SelectedItem) == selected,
                "The standalone view must keep pending listings out of the ranking and preserve the selected model.");
            fixture.ReleaseDetails();
            await UntilAsync(() => Key(list.Items[0]) == CatalogHubFixture.Compact,
                () => "Load more did not move the newly measured lightweight model up the list.");
            Require(Key(list.SelectedItem) == selected, "The background refresh should preserve the selected model.");
            list.SelectedIndex = 0;
            Require(variants.Items.Count == 2, "The default GGUF file picker should hide abliterated and companion variants.");
            fileType.SelectedIndex = 2;
            Require(list.Items.Count == 1 && Key(list.Items[0]) == CatalogHubFixture.Compact &&
                variants.Items.Count == 1 && !download.IsEnabled,
                "A projector should be discoverable through Companion files and unavailable for standalone download.");
            fileType.SelectedItem = "Abliterated";
            Require(list.Items.Count == 1 && Key(list.Items[0]) == CatalogHubFixture.Compact &&
                variants.Items.Count == 1 && download.IsEnabled,
                "Abliterated should expose the matching standalone variant.");
            fileType.SelectedIndex = 0;
            variants.SelectedIndex = 1;
            Click(refresh);
            await UntilAsync(() => refresh.IsEnabled && variants.Items.Count == 1 && Key(list.Items[0]) != CatalogHubFixture.Compact,
                () => "Refresh GGUF did not remove a stale file and rerank the updated model.");
            Require(Key(list.SelectedItem) == CatalogHubFixture.Compact, "Manual refresh should preserve the selected repository.");
            var cached = new ModelLibrary(data).Catalog.Where(entry => entry.IsStandalone &&
                entry.Remote?.Repository == CatalogHubFixture.Compact).ToArray();
            Require(cached.Length == 1 && cached[0].SizeBytes == CatalogHubFixture.RefreshedSize,
                "The refreshed repository should replace its offline cached details.");

            fixture.FailRefresh = true;
            Click(refresh);
            await UntilAsync(() => refresh.IsEnabled && status.Text.StartsWith("Could not refresh", StringComparison.Ordinal),
                () => "A failed refresh should finish with a retryable status.");
            Require(variants.Items.Count == 1 && Key(list.SelectedItem) == CatalogHubFixture.Compact,
                "The last usable details should remain after a Hub failure.");
            Click(order);
            await UntilAsync(() => list.Items.Count >= 11, () => "The four standalones and Ergo did not appear in Popular.");
            Require(Key(list.Items[0]) == CatalogHubFixture.Larger &&
                Key(list.SelectedItem) == CatalogHubFixture.Compact, "Popular-first order should ignore changes in the RAM estimate.");
            Require(Key(list.Items[4]) == ModelLibrary.ErgoRepository && !fixture.ErgoRequested,
                "The publisher card should stay in fifth place as verified results arrive, without its own GGUF request.");
        }
        finally { await view.StopAsync(); }
        Console.WriteLine("Desktop catalog passed one-click pagination, background ordering, manual replacement, and offline cache recovery.");
    }

    private sealed class CatalogHubFixture : HttpMessageHandler
    {
        public const string Compact = "Test/compact-GGUF";
        public const long RefreshedSize = 10L * 1024 * 1024 * 1024;
        public const string Larger = "Test/larger-GGUF";
        private const string Medium = "Test/medium-GGUF";
        private const string Large = "Test/large-GGUF";
        private readonly TaskCompletionSource details = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int compactRequests;
        public bool PageRequested { get; private set; }
        public bool ErgoRequested { get; private set; }
        public bool FailRefresh { get; set; }

        public void ReleaseDetails() => details.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models")
            {
                PageRequested = true;
                return Json(new[] { new { id = Larger }, new { id = Compact }, new { id = Medium }, new { id = Large },
                    new { id = ModelLibrary.ErgoRepository } });
            }
            if (path.Contains(ModelLibrary.ErgoRepository, StringComparison.Ordinal))
                ErgoRequested = true;
            if (request.Headers.Range?.Ranges.Single() is { From: 0, To: not null })
            {
                var header = ModelLibraryChecks.GgufHeader("qwen2", "model");
                var length = !path.StartsWith($"/{Compact}/", StringComparison.Ordinal) ? 4L * 1024 * 1024 * 1024 :
                    path.Contains(new string('b', 40), StringComparison.Ordinal) ? RefreshedSize :
                    path.EndsWith("chat-Q5_K_M.gguf", StringComparison.Ordinal) ? 128L * 1024 * 1024 : 64L * 1024 * 1024;
                var content = new ByteArrayContent(header);
                content.Headers.ContentRange = new ContentRangeHeaderValue(0, header.Length - 1, length);
                return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
            }
            if (!new[] { Larger, Compact, Medium, Large }.Any(repository => path == $"/api/models/{repository}") || FailRefresh)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            await details.Task.WaitAsync(token);
            var refreshed = path.EndsWith(Compact, StringComparison.Ordinal) && Interlocked.Increment(ref compactRequests) > 1;
            var size = path.EndsWith(Compact, StringComparison.Ordinal) ? 64L * 1024 * 1024 : 4L * 1024 * 1024 * 1024;
            return Json(new
            {
                sha = new string(refreshed ? 'b' : 'a', 40),
                gated = false,
                pipeline_tag = "text-generation",
                siblings = path.EndsWith(Compact, StringComparison.Ordinal) && !refreshed
                    ? new[] { new { rfilename = "chat-Q4_K_M.gguf", size }, new { rfilename = "chat-Q5_K_M.gguf", size = size * 2 },
                        new { rfilename = "chat-Obliterant-Q4_K_M.gguf", size }, new { rfilename = "chat-mmproj.gguf", size = 1024L } }
                    : new[] { new { rfilename = "chat-Q4_K_M.gguf", size = refreshed ? RefreshedSize : size } }
            });
        }

        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private static async Task CloseAsync(Window window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task UntilAsync(Func<bool> check, Func<string> message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(35);
        while (!check())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(message());
            await Task.Delay(20);
        }
    }

    private static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }
}
