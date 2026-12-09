using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class CodeWorkspaceChecks
{
    internal static Task RunAsync(string runtime, string model, string scratch, ChatWorkspace workspace = ChatWorkspace.Code)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await CheckAsync(runtime, model, scratch, workspace);
                    completion.TrySetResult();
                }
                catch (Exception error) { completion.TrySetException(error); }
                finally { app.Dispatcher.InvokeShutdown(); }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task CheckAsync(string runtime, string model, string scratch, ChatWorkspace workspace)
    {
        var name = workspace.ToString();
        var label = $"Arc {name}";
        var root = Directory.CreateDirectory(Path.Combine(scratch, Guid.NewGuid().ToString("N"))).FullName;
        var codeModel = Path.Combine(root, "code-chat.gguf");
        File.Copy(model, codeModel);
        var prefs = Path.Combine(root, "preferences.json");
        var vision = new
        {
            VisionModel = Path.Combine(runtime, "vision", "SmolVLM-256M-Instruct-Q8_0.gguf"),
            Projector = Path.Combine(runtime, "vision", "mmproj-SmolVLM-256M-Instruct-Q8_0.gguf")
        };
        var visionPreferences = Path.Combine(root, "vision-settings.json");
        File.WriteAllText(visionPreferences, JsonSerializer.Serialize(new
        {
            Version = 1, Model = vision.VisionModel, vision.Projector
        }));
        var today = DateTime.Today;
        var birthday = today.AddYears(-4).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var encryptedBirthday = ProtectedData.Protect(Encoding.UTF8.GetBytes(birthday), null, DataProtectionScope.CurrentUser);
        File.WriteAllText(prefs, JsonSerializer.Serialize(new
        {
            ModelPath = model,
            Models = new[] { model, codeModel },
            ChatModelNames = new Dictionary<string, string> { [model] = "Chat Fixture", [codeModel] = $"{name} Fixture" },
            Backend = (int)ComputeBackend.Cpu,
            ActionModelPath = (string?)null,
            ProfileUsername = "ProfileFixture",
            ProtectedProfileBirthDate = Convert.ToBase64String(encryptedBirthday),
            Code = workspace == ChatWorkspace.Code ? vision : null,
            Work = workspace == ChatWorkspace.Work ? vision : null
        }));
        var store = new SqliteConversationStore(Path.Combine(root, "chats.sqlite3"));
        var ordinary = store.CreateConversation();
        var initial = store.BeginTurn(ordinary.Id, "Ordinary history", "Fixture");
        store.SaveReply(initial with { Text = "Regular reply", Status = ReplyStatus.Completed });
        var window = new MainWindow(store, runtime, prefs, 0) { ShowActivated = false, ShowInTaskbar = false };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            for (var attempt = 0; attempt < 200 && !window.ModelStatus.Text.EndsWith("Ready", StringComparison.Ordinal); attempt++)
                await Task.Delay(50);
            Require(window.ModelStatus.Text.EndsWith("Ready", StringComparison.Ordinal), "The Arcanum model did not load.");
            var composer = Find<TextBox>(window, "Composer");
            var history = Find<ListBox>(window, "History");
            var sidebarMark = Find<Viewbox>(window, "SidebarArcanumMark");
            Require(sidebarMark.IsVisible && !sidebarMark.IsHitTestVisible,
                "Chat history should remain clickable over the sidebar mark.");
            composer.Text = "Arcanum draft";
            Switch(window, label);
            Require(window.Title == "Arcanum" && Find<TextBlock>(window, "ChatWorkspaceLabel").Text == label &&
                Find<TextBlock>(window, "ComposerCue").Text == $"Message {label}" &&
                history.Items.Count == 0 && composer.Text.Length == 0,
                $"{label} should open its own history and draft.");
            Require(sidebarMark.IsVisible && !sidebarMark.IsHitTestVisible,
                "An empty workspace should show the decorative sidebar mark.");
            var historySearch = Find<TextBox>(window, "HistorySearch");
            historySearch.Text = "no matches";
            Require(sidebarMark.IsVisible, "The sidebar mark should remain visible while searching history.");
            historySearch.Clear();
            composer.Text = $"{label} draft";
            Switch(window, "Arc Chat");
            Require(Find<TextBlock>(window, "ChatWorkspaceLabel").Text == "Arc Chat" &&
                history.Items.Count == 1 && composer.Text == "Arcanum draft",
                "Arcanum history and draft should return when switching back.");
            Switch(window, label);
            Require(composer.Text == $"{label} draft", "The unsent draft should survive a mode switch.");
            if (workspace == ChatWorkspace.Work)
            {
                Switch(window, "Arc Code");
                Require(composer.Text.Length == 0, "Arc Code should have a separate new draft from Arc Work.");
                composer.Text = "Code draft";
                Switch(window, label);
                Require(composer.Text == $"{label} draft", "Returning from Code should restore the Work draft.");
            }

            var destination = store.CreateConversation(workspace: workspace);
            var otherWorkspace = workspace == ChatWorkspace.Code ? ChatWorkspace.Work : ChatWorkspace.Code;
            var other = store.CreateConversation(workspace: otherWorkspace);
            var reply = store.BeginTurn(destination.Id, "Cross-workspace search fixture", "Fixture");
            store.SaveReply(reply with { Text = "A reply in the source workspace.", Status = ReplyStatus.Completed });
            store.SaveDraft(destination.Id, "Destination draft", workspace: workspace);
            Switch(window, "Arc Chat");
            var visible = history.Items.OfType<Conversation>().ToArray();
            Require(visible.Select(item => item.Id).ToHashSet().SetEquals([ordinary.Id, destination.Id, other.Id]) &&
                composer.Text == "Arcanum draft", "Arc Chat should show all three workspaces while restoring its own draft.");
            history.SelectedItem = visible.Single(item => item.Id == destination.Id);
            Require(Find<TextBlock>(window, "ChatWorkspaceLabel").Text == label &&
                history.SelectedItem is Conversation opened && opened.Id == destination.Id &&
                history.Items.OfType<Conversation>().All(item => item.Workspace == workspace) &&
                composer.Text == "Destination draft",
                "Opening a sidebar conversation should switch workspaces and restore the destination draft.");
            Switch(window, "Arc Chat");
            historySearch.Text = "Cross-workspace search fixture";
            var searchMatches = Find<ListBox>(window, "HistoryMatches");
            for (var attempt = 0; attempt < 40 && searchMatches.Items.Count == 0; attempt++)
                await Task.Delay(50);
            searchMatches.SelectedItem = searchMatches.Items.OfType<ConversationSearchMatch>()
                .First(item => item.ConversationId == destination.Id && item.MessageId is not null);
            Require(Find<TextBlock>(window, "ChatWorkspaceLabel").Text == label &&
                history.SelectedItem is Conversation found && found.Id == destination.Id &&
                composer.Text == "Destination draft",
                "Opening an Arc Chat search match should switch workspaces and keep the matching conversation selected.");
            Click(Find<Button>(window, "NewChatButton"));
            store.DeleteConversation(destination.Id);
            store.DeleteConversation(other.Id);

            Click(Find<Button>(window, "ComposerSettingsButton"));
            var workspaceVoice = Find<ComboBox>(window, "ComposerVoiceWorkspace");
            var voice = Find<ComboBox>(window, "ComposerVoiceChoice");
            Require(workspaceVoice.SelectedIndex == (int)workspace && voice.SelectedIndex >= 0,
                "Opening Composer should show the active workspace's voice.");
            var originalVoices = new HashSet<int>();
            foreach (var mode in Enum.GetValues<ChatWorkspace>())
            {
                workspaceVoice.SelectedIndex = (int)mode;
                Require(voice.SelectedIndex >= 0 && originalVoices.Add(voice.SelectedIndex),
                     $"Expected a distinct default voice for {mode}, found index {voice.SelectedIndex}.");
            }
            workspaceVoice.SelectedIndex = (int)workspace;
            voice.SelectedIndex = 6;
            workspaceVoice.SelectedIndex = (int)ChatWorkspace.Chat;
            Require(voice.SelectedIndex != 6, "Changing a workspace voice should leave the Arcanum choice intact.");
            workspaceVoice.SelectedIndex = (int)workspace;
            Require(voice.SelectedIndex == 6, "Returning to a workspace should restore its voice selection.");
            var speechPath = Path.Combine(root, "speech-settings.json");
            using (var savedSpeech = JsonDocument.Parse(File.ReadAllText(speechPath)))
                Require(savedSpeech.RootElement.GetProperty($"{name}Voice").GetProperty("LocalVoiceId").GetString()
                    == LocalVoiceSynthesis.Presets[6].Id, "The workspace voice should be saved to disk.");

            Click(Find<Button>(window, "ModelLibrarySettingsButton"));
            var library = (ModelLibraryView)Find<ContentControl>(window, "ModelLibraryPanel").Content;
            Require(library.FindName("ModelNameSection") is null,
                "The Library should leave model naming to the workspace tabs.");
            var tabs = Find<TabControl>(library, "ModelTabs");
            var shared = new SkillLibrary(Path.Combine(root, "Skills")).Save(null,
                "---\nname: Shared fixture skill\ndescription: Available everywhere.\n---\nShared fixture instructions.");
            foreach (var mode in Enum.GetValues<ChatWorkspace>())
            {
                tabs.SelectedItem = Find<TabItem>(library, $"{mode}ModelsTab");
                window.UpdateLayout();
                var introPicker = Find<Button>(library, $"{mode}IntroductionPicker");
                Require(Equals(introPicker.Content, "Workspace"),
                    $"{mode} should default to the workspace introduction.");
                Click(introPicker);
                CheckMenuTheme(introPicker.ContextMenu, checkPaletteChange: mode == workspace);
                Require(introPicker.ContextMenu.Items.OfType<MenuItem>()
                    .Select(item => item.Header).SequenceEqual(new object[] { "Workspace", "General" }),
                    $"{mode} should offer both introduction styles.");
                if (mode == workspace)
                {
                    var general = introPicker.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "General"));
                    general.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, general));
                }
                introPicker.ContextMenu.IsOpen = false;
                foreach (var role in new[] { "Chat", "Action", "Vision", "Projector" })
                {
                    var pickerButton = Find<Button>(library, $"{mode}{role}Picker");
                    Click(pickerButton);
                    CheckMenuTheme(pickerButton.ContextMenu);
                    pickerButton.ContextMenu.IsOpen = false;
                }
                var imagePack = Find<ChatImagePackView>(library, $"{mode}ImagePack");
                var imagePicker = Find<Button>(imagePack, "ImagePackPicker");
                Click(imagePicker);
                CheckMenuTheme(imagePicker.ContextMenu);
                imagePicker.ContextMenu.IsOpen = false;
                var manager = (SkillsView)Find<ContentControl>(library, $"{mode}SkillsView").Content;
                Require(Find<Button>(manager, "NewSkillButton") is { IsVisible: true, ActualWidth: > 0 } &&
                    Find<Button>(manager, "ImportSkillFolderButton") is { IsVisible: true, ActualWidth: > 0 } &&
                    Find<Button>(manager, "ImportSkillZipButton") is { IsVisible: true, ActualWidth: > 0 },
                    $"{mode} skill controls should be visible as soon as the tab opens.");
                var list = Find<ListBox>(manager, "SkillList");
                Require(list.Items.Count == 0, "A workspace starts with its own empty skill library.");
                Click(Find<Button>(manager, "NewSkillButton"));
                Find<TextBox>(manager, "MarkdownEditor").Text =
                    $"---\nname: Scoped fixture skill\ndescription: Workspace skill.\n---\n{mode} only instructions.";
                Click(Find<Button>(manager, "SaveButton"));
                Require(list.Items.Count == 1, "Creating a skill should install it only in this workspace.");
            }
            using (var updated = JsonDocument.Parse(File.ReadAllText(prefs)))
                Require(updated.RootElement.GetProperty("Desktop").GetProperty($"{name}Introduction").GetInt32() ==
                    (int)IntroductionStyle.General, "Save the introduction style for the selected workspace.");
            var introPrompt = window.EffectiveSystemPrompt(model) ?? "";
            Require(introPrompt.Contains($"The active workspace is {label}.", StringComparison.Ordinal) &&
                introPrompt.Contains("Omit model and workspace names", StringComparison.Ordinal),
                "General should keep the workspace role and use a plain greeting with any selected model.");
            Require(new SkillLibrary(Path.Combine(root, "Skills")).GetSkills().Any(skill => skill.Id == shared.Id) &&
                new SkillLibrary(Path.Combine(root, "Skills")).GetSkills().All(skill => skill.Name != "Scoped fixture skill"),
                "The general skill library should keep its own installs.");

            var chatTab = Find<TabItem>(library, "ChatModelsTab");
            Require(tabs.Items.IndexOf(chatTab) + 1 == tabs.Items.IndexOf(Find<TabItem>(library, "CodeModelsTab")),
                "The Chat model settings tab should appear immediately before Code.");
            tabs.SelectedItem = chatTab;
            window.UpdateLayout();
            FrameworkElement[] chatRows =
            [
                Find<Button>(library, "ChatChatPicker"), Find<TextBox>(library, "ChatModelNameInput"),
                Find<Button>(library, "ChatAgentConfig"), Find<Button>(library, "ChatMemoryFile"),
                Find<Button>(library, "ChatActionPicker"), Find<Button>(library, "ChatVisionPicker"),
                Find<Button>(library, "ChatProjectorPicker")
            ];
            var rowPositions = chatRows.Select(row => row.TranslatePoint(new Point(0, 0), library).Y).ToArray();
            Require(chatRows.All(row => row.IsVisible) &&
                rowPositions.Zip(rowPositions.Skip(1)).All(pair => pair.First < pair.Second),
                "The Arc Chat model rows should match the order in Arc Code and Arc Work.");
            var chatPicker = (Button)chatRows[0];
            ChooseRoleOption(chatPicker, "Clear selection");
            using (var updated = JsonDocument.Parse(File.ReadAllText(prefs)))
                Require(updated.RootElement.GetProperty("ModelPath").ValueKind == JsonValueKind.Null &&
                    updated.RootElement.GetProperty("Workspace").GetInt32() == (int)workspace,
                    "Clearing the Arc Chat model should leave the active workspace unchanged.");
            for (var attempt = 0; attempt < 80 && chatPicker.Content is "Choose model…"; attempt++)
            {
                Click(chatPicker);
                var original = chatPicker.ContextMenu.Items.OfType<MenuItem>().FirstOrDefault(item =>
                    Equals(item.Header, "Chat Fixture"));
                if (original is null)
                {
                    chatPicker.ContextMenu.IsOpen = false;
                    await Task.Delay(125);
                    continue;
                }
                original.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, original));
                chatPicker.ContextMenu.IsOpen = false;
            }
            using (var updated = JsonDocument.Parse(File.ReadAllText(prefs)))
                Require(updated.RootElement.GetProperty("ModelPath").GetString() == model,
                    "Selecting a model on the Arc Chat tab should save the Arc Chat model.");

            var actionPicker = (Button)chatRows[4];
            Require(Equals(actionPicker.Content, "Use chat model"),
                "Legacy Arc Chat preferences should default to Use chat model.");
            ChooseRoleOption(actionPicker, "Off");
            using (var updated = JsonDocument.Parse(File.ReadAllText(prefs)))
                Require(updated.RootElement.GetProperty("ActionModelPath").ValueKind == JsonValueKind.Null &&
                    updated.RootElement.GetProperty("ActionModelOff").GetBoolean() && Equals(actionPicker.Content, "Off"),
                    "An explicit Arc Chat Off choice should be saved separately from the default.");
            ChooseRoleOption(actionPicker, "Use chat model");
            using (var updated = JsonDocument.Parse(File.ReadAllText(prefs)))
                Require(updated.RootElement.GetProperty("ActionModelPath").GetString() == "" &&
                    !updated.RootElement.GetProperty("ActionModelOff").GetBoolean(),
                    "The Arc Chat Action picker should save Use chat model.");

            var projectorPicker = (Button)chatRows[6];
            Require(Equals(projectorPicker.Content, Path.GetFileName(vision.Projector)),
                "The Arc Chat Projector picker should show the existing file override.");
            ChooseRoleOption(projectorPicker, "Use bundled projector");
            using (var updated = JsonDocument.Parse(File.ReadAllText(visionPreferences)))
                Require(updated.RootElement.GetProperty("Projector").ValueKind == JsonValueKind.Null &&
                    updated.RootElement.GetProperty("Model").GetString() == vision.VisionModel &&
                    Equals(projectorPicker.Content, "Bundled projector"),
                    "Resetting the Arc Chat projector should preserve the vision model override.");

            void ChooseRoleOption(Button anchor, string label)
            {
                Click(anchor);
                var item = anchor.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label));
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                anchor.ContextMenu.IsOpen = false;
            }
            Require(window.FindName("OpenAgentConfigButton") is null, "The old Agent config shortcut should be moved.");
            var chatConfig = Find<Button>(library, "ChatAgentConfig");
            var workspaceConfig = Find<Button>(library, $"{name}AgentConfig");
            Require(chatConfig.IsEnabled && !workspaceConfig.IsEnabled,
                "Agent config should require a model on its own tab.");
            var chatMemory = Find<Button>(library, "ChatMemoryFile");
            Require(chatMemory.IsEnabled && Find<Button>(library, $"{name}MemoryFile").IsEnabled,
                "Memory should remain available before choosing a model.");
            string? revealed = null;
            library.RevealWorkspaceFile = path => revealed = path;
            Click(chatConfig);
            Require(revealed == window.AgentConfigPath(model) && File.Exists(revealed),
                "The Chat shortcut should open the Arcanum model's TOML.");
            var chatConfigPath = revealed!;
            const string instructions = "instructions = '''\nKeep the chat config intact.\n'''\n";
            File.WriteAllText(chatConfigPath, instructions);
            Click(chatConfig);
            Require(File.ReadAllText(chatConfigPath) == instructions, "Opening a config should preserve its contents.");
            Click(chatMemory);
            var memoryPath = Path.Combine(root, "chat-personalization.json");
            Require(revealed == memoryPath && File.Exists(memoryPath),
                "The Memory shortcut should select the shared file, creating it when needed.");
            new ChatPersonalizationStore(root).SaveEntry(null, "Fixture memory.");
            var chatName = Find<TextBox>(library, "ChatModelNameInput");
            chatName.Text = "Arcanum Fixture";
            Click(Find<Button>(library, "ChatSaveModelName"));
            Require(Find<TextBlock>(library, "ChatModelNameStatus").Text == "Saved." &&
                window.EffectiveSystemPrompt(model)?.Contains("Arcanum Fixture", StringComparison.Ordinal) == true &&
                window.EffectiveSystemPrompt(codeModel)?.Contains("Arcanum Fixture", StringComparison.Ordinal) != true,
                "The Chat tab should rename the Arcanum model even while a specialized workspace is active.");
            Find<TabControl>(library, "ModelTabs").SelectedItem = Find<TabItem>(library, $"{name}ModelsTab");
            var picker = Find<Button>(library, $"{name}ChatPicker");
            MenuItem? choice = null;
            for (var attempt = 0; attempt < 80 && choice is null; attempt++)
            {
                Click(picker);
                choice = picker.ContextMenu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, $"{name} Fixture"));
                if (choice is null)
                {
                    picker.ContextMenu.IsOpen = false;
                    await Task.Delay(125);
                }
            }
            if (choice is null)
                throw new InvalidOperationException($"The {name} tab did not offer the registered chat model.");
            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, choice));
            picker.ContextMenu.IsOpen = false;
            Require(workspaceConfig.IsEnabled, "Picking a model should enable Agent config on its tab.");
            Click(workspaceConfig);
            Require(revealed == window.AgentConfigPath(codeModel) && File.Exists(revealed),
                "The workspace shortcut should select its own model's TOML.");
            Click(Find<Button>(library, $"{name}MemoryFile"));
            Require(revealed == memoryPath && new ChatPersonalizationStore(root).Entries.Single().Text == "Fixture memory.",
                "The workspace Memory shortcut should select the same file and preserve its contents.");
            var alias = $"{name} Assistant";
            var modelName = Find<TextBox>(library, $"{name}ModelNameInput");
            Require(modelName.Text == $"{name} Fixture", "The model name editor should show the saved name.");
            modelName.Text = alias;
            Click(Find<Button>(library, $"{name}SaveModelName"));
            Require(Equals(picker.Content, alias), "The chat picker should show the updated model name.");
            Click(Find<Button>(window, "HomeButton"));
            Require(Find<TextBlock>(window, "ModelPickerLabel").Text == alias,
                "The composer should show the updated model name.");
            var paperclip = Find<Button>(window, "ComposerFilesButton");
            CheckCalculator(window, paperclip);
            var media = Find<Button>(window, "MediaMenuButton");
            Require(paperclip.ContextMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Header, "Project tools…")) &&
                media.ContextMenu.Items.OfType<MenuItem>().All(item => item.Header is not ("Choose skill…" or "Project tools…")),
                "Skills and project tools belong in the paperclip menu.");
            var historyMenu = typeof(MainWindow).GetField("historyMenu",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            foreach (var mode in Enum.GetValues<ChatWorkspace>())
            {
                Switch(window, $"Arc {mode}");
                if (mode != workspace)
                    Require(window.EffectiveSystemPrompt(model)?.Contains($"welcome the user to Arc {mode}", StringComparison.Ordinal) == true,
                        $"Changing {label} should leave the {mode} workspace greeting selected.");
                SelectSkill("Shared fixture skill");
                Require(window.EffectiveSystemPrompt(model)?.Contains("Shared fixture instructions.", StringComparison.Ordinal) == true,
                    "The General skill should be usable in every workspace.");
                SelectSkill("Scoped fixture skill");
                var scopedPrompt = window.EffectiveSystemPrompt(model) ?? "";
                Require(scopedPrompt.Contains($"{mode} only instructions.", StringComparison.Ordinal) &&
                    Enum.GetValues<ChatWorkspace>().Where(other => other != mode)
                        .All(other => !scopedPrompt.Contains($"{other} only instructions.", StringComparison.Ordinal)),
                    "The composer should load its own workspace's skill instructions.");
            }

            void SelectSkill(string skillName)
            {
                var choose = paperclip.ContextMenu.Items.OfType<MenuItem>()
                    .Single(item => Equals(item.Header, "Choose skill…"));
                choose.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, choose));
                var menu = (ContextMenu)historyMenu.GetValue(window)!;
                Require(menu.PlacementTarget == paperclip, "The skill picker should open from the paperclip.");
                var option = menu.Items.OfType<MenuItem>()
                    .Single(item => ((string)item.Header).StartsWith(skillName, StringComparison.Ordinal));
                option.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, option));
            }
            Switch(window, label);
            var system = window.EffectiveSystemPrompt(codeModel) ?? "";
            Require(system.Contains($"{workspace} only instructions.", StringComparison.Ordinal),
                "Draft skill selections should survive switching workspaces.");
            SelectSkill("Use no skill");
            var monthAndDay = today.ToString("MMMM d", CultureInfo.InvariantCulture);
            Require(system.Contains(alias, StringComparison.Ordinal) &&
                system.Contains("ProfileFixture", StringComparison.Ordinal) &&
                system.Contains($"birthday is on {monthAndDay}", StringComparison.Ordinal) &&
                !system.Contains(birthday, StringComparison.Ordinal),
                $"The {name} chat prompt should use the model nickname, username, and birthday month and day.");

            var picture = Path.Combine(root, "sample.png");
            var drawing = new DrawingVisual();
            using (var canvas = drawing.RenderOpen())
            {
                canvas.DrawRectangle(Brushes.White, null, new Rect(0, 0, 320, 240));
                canvas.DrawRectangle(Brushes.Blue, null, new Rect(85, 45, 150, 150));
            }
            var bitmap = new RenderTargetBitmap(320, 240, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(picture))
                png.Save(file);

            composer.Text = "What color is the square in this image?";
            await window.ReviewChatFileAsync(picture);
            await window.SendAsync();
            var code = store.ListConversations().Single(item => item.Workspace == workspace);
            var messages = store.ReadMessages(code.Id);
            Require(messages.Count == 2 && messages[0].Text.Contains("sample.png", StringComparison.Ordinal) &&
                messages[1].Status == ReplyStatus.Completed &&
                messages[1].ModelKey == LlamaWorker.KeyForModelPath(codeModel) &&
                messages[1].Text.Contains("blue", StringComparison.OrdinalIgnoreCase),
                $"The {name} chat model should answer from the selected vision model's evidence in a single turn.");
            Require(store.ReadDraft(null, workspace: workspace).Length == 0 && store.ReadDraft(ordinary.Id) == "Arcanum draft",
                $"Sending in {name} should clear only that workspace's draft.");

            var exported = Path.Combine(root, "code-chat.json");
            ConversationTransfer.WriteBundle(exported, store.ExportConversation(code.Id));
            var transferred = store.ImportConversations(ConversationTransfer.Read(exported).Conversations).Single();
            Require(transferred.Workspace == workspace &&
                store.ForkConversation(code.Id, messages[1].Id).Chat.Workspace == workspace,
                "Chats should retain their workspace on export/import and branching.");
            Require(store.SearchConversations("square", workspace: ChatWorkspace.Chat).Count == 0 &&
                store.SearchConversations("square", workspace: workspace).Count > 0,
                "History search should stay within its workspace.");
            Console.WriteLine($"{label} switching, isolated drafts/history, independent model selection, and single-reply vision handoff passed.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static void Switch(MainWindow window, string title)
    {
        if (Find<TextBlock>(window, "ComposerCue").Text == $"Message {title}")
            return;
        var button = Find<Button>(window, "ChatWorkspacePicker");
        Click(button);
        var item = button.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, title));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        button.ContextMenu.IsOpen = false;
    }

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        (T)(root.FindName(name) ?? throw new InvalidOperationException($"Missing control {name}."));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static void CheckCalculator(MainWindow owner, Button paperclip)
    {
        var menu = paperclip.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Calculator…"));
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
        var calculator = owner.OwnedWindows.OfType<CalculatorWindow>().Single();
        try
        {
            var display = Find<TextBox>(calculator, "Display");
            var keys = ((StackPanel)calculator.Content).Children.OfType<Grid>().Single().Children.OfType<Button>();
            void Press(string tag) => Click(keys.Single(key => Equals(key.Tag, tag)));
            void Type(string value)
            {
                foreach (var character in value)
                {
                    var composition = new System.Windows.Input.TextComposition(
                        System.Windows.Input.InputManager.Current, display, character.ToString());
                    display.RaiseEvent(new System.Windows.Input.TextCompositionEventArgs(
                        System.Windows.Input.Keyboard.PrimaryDevice, composition)
                        { RoutedEvent = System.Windows.Input.TextCompositionManager.PreviewTextInputEvent });
                }
            }

            Press("7");
            Press("*");
            Press("6");
            Press("=");
            Require(display.Text == "42", "Calculator should accept mouse input.");
            Type("12.5/2");
            var enter = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(display)!, Environment.TickCount, System.Windows.Input.Key.Enter)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            display.RaiseEvent(enter);
            Require(decimal.Parse(display.Text, CultureInfo.CurrentCulture) == 6.25m && enter.Handled,
                "Calculator should accept typed numbers, decimals, operators, and Enter.");
            Type("1/0=");
            Require(display.Text == "Cannot divide by zero", "Calculator should handle division by zero.");
            Type("9-4=");
            Require(display.Text == "5", "Numeric input should recover after a calculation error.");
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, menu));
            Require(owner.OwnedWindows.OfType<CalculatorWindow>().Single() == calculator,
                "Reopening the calculator should focus the existing window.");
            var app = (App)Application.Current;
            try
            {
                var original = calculator.Background;
                app.ApplyPalette(light: true);
                Require(!Equals(calculator.Background, original) && Equals(calculator.Background, app.FindResource("Panel")),
                    "The calculator should follow theme changes while open.");
            }
            finally
            {
                app.ApplyPalette(light: false);
            }
        }
        finally
        {
            calculator.Close();
        }
    }

    private static void CheckMenuTheme(ContextMenu menu, bool checkPaletteChange = false)
    {
        menu.ApplyTemplate();
        var surface = menu.Template.FindName("MenuSurface", menu) as Border
            ?? throw new InvalidOperationException("An in-app menu should use the Arcanum menu template.");
        Require(Equals(surface.Background, Application.Current.FindResource("Panel")),
            "The menu should use the active theme's panel brush.");
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.IsChecked) is { } selected)
        {
            selected.ApplyTemplate();
            Require(selected.Template.FindName("MenuCheckmark", selected) is FrameworkElement { Visibility: Visibility.Visible },
                "A checked menu item should display its themed checkmark.");
        }
        if (checkPaletteChange)
        {
            var background = surface.Background;
            var app = (App)Application.Current;
            try
            {
                app.ApplyPalette(light: true);
                Require(!Equals(surface.Background, background) && Equals(surface.Background, app.FindResource("Panel")),
                    "An open menu should follow a theme change.");
            }
            finally
            {
                app.ApplyPalette(light: false);
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
