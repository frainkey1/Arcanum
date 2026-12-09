using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class Pass6DesktopChecks
{
    public static Task RunAsync(string runtime, string model, string scratch, bool actionModel = false, ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false);
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (actionModel)
                        await ExerciseActionModelAsync(runtime, model, scratch, workspace);
                    else
                        await ExerciseAsync(runtime, model, scratch);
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

    private static async Task ExerciseActionModelAsync(string runtime, string model, string scratch, ChatWorkspace workspace)
    {
        var specialized = workspace != ChatWorkspace.Chat;
        var data = Directory.CreateDirectory(Path.Combine(scratch, $"action-model-{Guid.NewGuid():N}")).FullName;
        var actionModel = Path.Combine(data, "action-fixture.gguf");
        File.Copy(model, actionModel);
        var prefs = Path.Combine(data, "preferences.json");
        File.WriteAllText(prefs, JsonSerializer.Serialize(new
        {
            ModelPath = model,
            Models = new[] { model, actionModel },
            ChatModelNames = new Dictionary<string, string> { [actionModel] = "Action Fixture" },
            Backend = (int)ComputeBackend.Cpu,
            Workspace = workspace,
            Code = workspace == ChatWorkspace.Code ? new { ChatModel = model } : null,
            Work = workspace == ChatWorkspace.Work ? new { ChatModel = model } : null
        }));
        var store = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3"));
        var project = store.CreateProject(new ProjectDetails("Action fixture"));
        var conversation = store.CreateConversation(project.Id, workspace);
        var folder = new TeamWorkspaceStore(data).Open(project.Id, project.Name).Folder;
        File.WriteAllText(Path.Combine(folder, "fixture.txt"), "The project color is turquoise.");

        var window = new MainWindow(store, runtime, prefs, 0) { ShowActivated = false, ShowInTaskbar = false };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            for (var attempt = 0; !window.ModelStatus.Text.EndsWith("Ready", StringComparison.Ordinal) && attempt < 200; attempt++)
                await Task.Delay(100);
            if (!window.ModelStatus.Text.EndsWith("Ready", StringComparison.Ordinal))
                throw new InvalidOperationException($"The startup model did not load. {window.ModelStatus.Text}");
            Click(Find<Button>(window, "ModelLibrarySettingsButton"));
            var library = (ModelLibraryView)Find<ContentControl>(window, "ModelLibraryPanel").Content;
            Find<TabControl>(library, "ModelTabs").SelectedItem = Find<TabItem>(library, $"{workspace}ModelsTab");
            var picker = Find<Button>(library, $"{workspace}ActionPicker");
            if (!specialized && !Equals(picker.ToolTip, "coding/workflow"))
                throw new InvalidOperationException("Action should use the coding/workflow tooltip.");

            MenuItem? choice = null;
            for (var attempt = 0; attempt < 80 && choice is null; attempt++)
            {
                Click(picker);
                choice = picker.ContextMenu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Header, "Action Fixture"));
                if (choice is null)
                {
                    picker.ContextMenu.IsOpen = false;
                    await Task.Delay(125);
                }
            }
            if (choice is null)
                throw new InvalidOperationException("The registered action model did not appear in the picker.");
            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, choice));
            picker.ContextMenu.IsOpen = false;
            using var saved = JsonDocument.Parse(File.ReadAllText(prefs));
            var selection = specialized ? saved.RootElement.GetProperty(workspace.ToString()).GetProperty("ActionModel")
                : saved.RootElement.GetProperty("ActionModelPath");
            if (selection.GetString() != actionModel)
                throw new InvalidOperationException("The model choice should be persisted.");
            Click(Find<Button>(window, "HomeButton"));

            var request = "Read the project file fixture.txt and tell me what color is written in it.";
            var composer = Find<TextBox>(window, "Composer");
            composer.Text = request;
            for (var attempt = 0; !window.CanSend && attempt < 200; attempt++)
                await Task.Delay(100);
            if (!window.CanSend)
                throw new InvalidOperationException($"The chat model was not ready to send. {window.ModelStatus.Text}");
            using var approvalTimer = new CancellationTokenSource();
            var approval = ApproveAsync();
            await window.SendAsync();
            approvalTimer.Cancel();
            if (!await approval)
                throw new InvalidOperationException("The request did not offer approval for fixture.txt.");

            var proposals = new ProjectToolQueue(data).List(project.Id);
            var messages = store.ReadMessages(conversation.Id);
            if (proposals.Count != 1 || proposals[0] is not { Kind: ProjectToolKind.Read,
                    Target: "fixture.txt", Status: ProjectToolStatus.Completed, Result: var output } ||
                !output.Contains("turquoise", StringComparison.OrdinalIgnoreCase) ||
                messages.Count != 2 || messages[0].Text != request ||
                messages[1].Status != ReplyStatus.Completed ||
                !messages[1].Text.Contains("turquoise", StringComparison.OrdinalIgnoreCase) ||
                messages[1].ModelKey != LlamaWorker.KeyForModelPath(model))
                throw new InvalidOperationException("The approved action and the chat model's answer should share one conversation turn.");
            Console.WriteLine($"{(specialized ? $"Local {workspace}" : "Arcanum")} action selection, approval and same-chat handoff passed.");

            async Task<bool> ApproveAsync()
            {
                while (!approvalTimer.IsCancellationRequested)
                {
                    var dialog = Application.Current.Windows.OfType<MessagePrompt>()
                        .FirstOrDefault(item => item.Title == "Allow project action?");
                    if (dialog is not null)
                    {
                        var correct = Find<TextBlock>(dialog, "PromptMessage").Text.Contains("Read fixture.txt", StringComparison.Ordinal);
                        Click(Find<StackPanel>(dialog, "Actions").Children.OfType<Button>()
                            .Single(item => Equals(item.Content, correct ? "_Yes" : "_No")));
                        return correct;
                    }
                    await Task.Delay(100);
                }
                return false;
            }
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task ExerciseAsync(string runtime, string model, string scratch)
    {
        var data = Directory.CreateDirectory(Path.Combine(scratch, $"pass6-desktop-{Guid.NewGuid():N}")).FullName;
        var prefs = Path.Combine(data, "preferences.json");
        File.WriteAllText(prefs, JsonSerializer.Serialize(new { Models = new[] { model }, Backend = (int)ComputeBackend.Cpu, ProfileUsername = "Sh1t" }));
        var store = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3"));
        var project = store.CreateProject(new ProjectDetails("Pass 6 fixture"));
        var team = new TeamWorkspaceStore(data).Open(project.Id, project.Name);
        var file = Path.Combine(team.Folder, "fixture.txt");
        File.WriteAllText(file, "Original text");
        var skill = new SkillLibrary(Path.Combine(data, "Skills")).GetSkills().First(item => item.IsEnabled);
        var projectSettings = new ProjectSkillSettings(data);
        projectSettings.SetProject(project.Id, skill.Id);
        projectSettings.SetProjectModel(project.Id, model);
        new ChatPersonalizationStore(data).SaveEntry(null, "Prefers short cooking instructions.");
        var window = new MainWindow(store, runtime, prefs, 0, _ => model)
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 1130, Height = 760
        };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            var sidebarInfo = Find<Border>(window, "ChatSidebarInfo");
            if (!sidebarInfo.IsVisible || string.IsNullOrWhiteSpace(Find<TextBlock>(window, "SidebarTime").Text) ||
                string.IsNullOrWhiteSpace(Find<TextBlock>(window, "SidebarDate").Text) ||
                Find<TextBlock>(window, "SidebarWeather").IsVisible)
                throw new InvalidOperationException("New profiles should show date and time in the chat sidebar with weather off.");
            Capture(Find<Grid>(window, "WindowLayout"), data, "rounded-home");
            var today = new DateOnly(2026, 12, 7);
            if (MainWindow.ProfileAgeRange(today.AddYears(-18), today) != "18 and over" ||
                MainWindow.ProfileAgeRange(today.AddYears(-18).AddDays(1), today) != "Under 18")
                throw new InvalidOperationException("The age range must change on the eighteenth birthday.");
            Click(Find<Button>(window, "ChatSettingsButton"));
            if (!Find<Button>(window, "ExportDataButton").IsEnabled || !Find<Button>(window, "ImportDataButton").IsEnabled)
                throw new InvalidOperationException("Chat settings should offer app-wide import and export.");
            var memoryOption = Find<CheckBox>(window, "ChatMemoryOption");
            var toolMemoryOption = Find<CheckBox>(window, "ChatToolMemoryOption");
            var writingStyleOption = Find<CheckBox>(window, "ChatWritingStyleOption");
            if (memoryOption.IsChecked != false || toolMemoryOption.IsChecked != false || writingStyleOption.IsChecked != false ||
                !Find<Button>(window, "ManageChatMemoryButton").IsEnabled)
                throw new InvalidOperationException("Personalization should be opt-in with accessible memory management.");
            memoryOption.IsChecked = true;
            memoryOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, memoryOption));
            if (!toolMemoryOption.IsEnabled)
                throw new InvalidOperationException("Tool-assisted memory should be configurable when memory is on.");
            var memoryManagerShowsNote = false;
            if (window.EffectiveSystemPrompt(model)?.Contains("Prefers short cooking instructions.", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("Enabled memories must enter the live chat system prompt.");
            memoryOption.IsChecked = false;
            memoryOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, memoryOption));
            if (toolMemoryOption.IsEnabled || window.EffectiveSystemPrompt(model)?.Contains("Prefers short cooking instructions.", StringComparison.Ordinal) == true)
                throw new InvalidOperationException("Turning off memory should stop memory use and make tool learning unavailable.");
            _ = window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var manager = Application.Current.Windows.OfType<ChatMemoryWindow>().Single();
                memoryManagerShowsNote = Find<ListBox>(manager, "MemoryEntries").Items.Count == 1;
                manager.Close();
            }));
            Click(Find<Button>(window, "ManageChatMemoryButton"));
            if (!memoryManagerShowsNote)
                throw new InvalidOperationException("The manager should show the saved note.");
            var sidebarOption = Find<CheckBox>(window, "SidebarInfoOption");
            var dateOption = Find<CheckBox>(window, "SidebarDateOption");
            var timeOption = Find<CheckBox>(window, "SidebarTimeOption");
            var weatherOption = Find<CheckBox>(window, "SidebarWeatherOption");
            var locationLabel = Find<Label>(window, "WeatherSearchLabel");
            if (locationLabel.Foreground is not SolidColorBrush labelBrush ||
                window.FindResource("Text") is not SolidColorBrush textBrush ||
                labelBrush.Color != textBrush.Color)
                throw new InvalidOperationException("The city or postal code label should use the app's white text.");
            if (dateOption.IsChecked != true || timeOption.IsChecked != true || weatherOption.IsChecked != false ||
                Find<StackPanel>(window, "WeatherSetup").IsVisible)
                throw new InvalidOperationException("Chat settings should expose separate date, time and weather preferences.");
            sidebarOption.IsChecked = false;
            sidebarOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, sidebarOption));
            if (sidebarInfo.Visibility != Visibility.Collapsed || dateOption.IsChecked != true || timeOption.IsChecked != true)
                throw new InvalidOperationException("The master switch should hide the card and preserve the individual choices.");
            sidebarOption.IsChecked = true;
            sidebarOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, sidebarOption));
            if (sidebarInfo.Visibility != Visibility.Visible)
                throw new InvalidOperationException("The master switch should restore the card.");
            foreach (var option in new[] { dateOption, timeOption })
            {
                option.IsChecked = false;
                option.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, option));
            }
            if (sidebarInfo.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The sidebar card should collapse when all its information is disabled.");
            weatherOption.IsChecked = true;
            weatherOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, weatherOption));
            var weatherSetup = Find<StackPanel>(window, "WeatherSetup");
            var weatherLine = Find<TextBlock>(window, "SidebarWeather");
            await WaitUntilAsync(() => weatherSetup.IsVisible && weatherLine.Text == "Set a weather location",
                () => $"Weather setup visibility was {weatherSetup.Visibility} ({weatherSetup.IsVisible}) and sidebar text was '{weatherLine.Text}'.");
            var locations = Find<ComboBox>(window, "WeatherLocationResults");
            locations.ItemsSource = new[] { new SidebarWeatherLocation("Springfield", "Illinois", "United States", 39.8, -89.64) };
            locations.SelectedIndex = 0;
            Click(Find<Button>(window, "UseWeatherLocationButton"));
            if (Find<TextBlock>(window, "WeatherSelectedLocation").Text != "Springfield, Illinois, United States")
                throw new InvalidOperationException("Confirming a search result should store the chosen weather location.");
            weatherOption.IsChecked = false;
            weatherOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, weatherOption));
            using (var sidebarPrefs = JsonDocument.Parse(File.ReadAllText(prefs)))
            {
                var sidebar = sidebarPrefs.RootElement.GetProperty("Desktop");
                if (sidebar.GetProperty("ShowSidebarTime").GetBoolean() || sidebar.GetProperty("ShowSidebarDate").GetBoolean())
                    throw new InvalidOperationException("Date and time preferences should persist independently.");
            }
            var birthday = Find<CheckBox>(window, "HappyBirthdayOption");
            var localToday = DateOnly.FromDateTime(DateTime.Today);
            if (birthday.IsChecked != false || birthday.IsEnabled || window.WithBirthdaySuggestion(null, localToday) is not null)
                throw new InvalidOperationException("Birthday suggestions require a saved profile date.");
            if (window.EffectiveSystemPrompt(model)?.Contains("preferred nickname", StringComparison.Ordinal) == true)
                throw new InvalidOperationException("A profanity username saved by an older build must stay out of chat.");
            Click(Find<Button>(window, "ModelLibrarySettingsButton"));
            var library = (ModelLibraryView)Find<ContentControl>(window, "ModelLibraryPanel").Content;
            Find<TabControl>(library, "ModelTabs").SelectedItem = Find<TabItem>(library, "ModelDefaultsTab");
            var minimum = Find<Slider>(library, "MinimumModelContext");
            var guardrails = Find<ComboBox>(library, "ModelGuardrailChoice");
            if (minimum.Value != 4096 || guardrails.SelectedIndex != 2)
                throw new InvalidOperationException("Model Defaults should start with a 4,096-token minimum and Balanced guardrails.");
            minimum.Value = 6144;
            guardrails.SelectedIndex = 4;
            var limit = Find<TextBox>(library, "CustomModelLimit");
            limit.Text = "8";
            Click(Find<Button>(library, "SaveModelDefaults"));
            using (var modelPrefs = JsonDocument.Parse(File.ReadAllText(prefs)))
            {
                var defaults = modelPrefs.RootElement.GetProperty("Desktop").GetProperty("ModelDefaults");
                if (defaults.GetProperty("MinimumContext").GetInt32() != 6144 ||
                    defaults.GetProperty("Guardrail").GetInt32() != 4 || defaults.GetProperty("CustomLimitGiB").GetDouble() != 8)
                    throw new InvalidOperationException("Model defaults must persist the context floor, guardrail mode and custom cap.");
            }
            Capture(Find<Grid>(window, "WindowLayout"), data, "model-defaults");
            await CheckLocalProfileAsync(window, prefs, data);
            if (window.EffectiveSystemPrompt(model) is not { } profilePrompt ||
                !profilePrompt.Contains("preferred nickname is \"local-profile\"", StringComparison.Ordinal) ||
                profilePrompt.Contains("Profile fixture", StringComparison.Ordinal) ||
                !Equals(Find<Label>(window, "ProfileNameLabel").Content, "First/Last Name"))
                throw new InvalidOperationException("Chat should use the saved username as the nickname and keep the full name in the profile.");
            Click(Find<Button>(window, "ChatSettingsButton"));
            var birthdayText = localToday.ToString("MMMM d", System.Globalization.CultureInfo.InvariantCulture);
            if (birthday.IsChecked != true || !birthday.IsEnabled ||
                window.WithBirthdaySuggestion("Existing guidance.", localToday.AddDays(-5)) is not { } suggestion ||
                !suggestion.StartsWith("Existing guidance.", StringComparison.Ordinal) ||
                !suggestion.Contains(birthdayText, StringComparison.Ordinal) ||
                window.EffectiveSystemPrompt(model)?.Contains(birthdayText, StringComparison.Ordinal) != true ||
                window.WithBirthdaySuggestion(null, localToday.AddDays(-6)) is not null ||
                window.WithBirthdaySuggestion(null, localToday.AddDays(1)) is not null)
                throw new InvalidOperationException("Birthday suggestions must default on for the five days before and on the birthday.");
            birthday.IsChecked = false;
            birthday.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, birthday));
            using (var birthdayPrefs = JsonDocument.Parse(File.ReadAllText(prefs)))
            {
                if (window.WithBirthdaySuggestion("Existing guidance.", localToday) != "Existing guidance." ||
                    birthdayPrefs.RootElement.GetProperty("Desktop").GetProperty("HappyBirthdayEnabled").GetBoolean())
                    throw new InvalidOperationException("Turning the birthday suggestion off must remove it and save the preference.");
            }
            Click(Find<Button>(window, "GeneralSettingsButton"));
            var picker = Find<ComboBox>(window, "CloseConfirmationOption");
            await WaitUntilAsync(() => picker.IsLoaded && picker.IsVisible, () => "The General settings picker did not load.");
            picker.ApplyTemplate();
            if (picker.Template.FindName("Picker", picker) is not Border { CornerRadius.TopLeft: >= 12 })
                throw new InvalidOperationException("Settings combo boxes must use the rounded picker.");
            picker.IsDropDownOpen = true;
            await WaitUntilAsync(() => picker.Template.FindName("PART_Popup", picker) is System.Windows.Controls.Primitives.Popup { IsOpen: true },
                () => "The rounded picker did not open its drop-down.");
            picker.IsDropDownOpen = false;
            Capture(Find<Grid>(window, "WindowLayout"), data, "rounded-settings");
            Click(Find<Button>(window, "ComposerSettingsButton"));
            var voices = Find<ComboBox>(window, "ComposerVoiceChoice");
            var speed = Find<ComboBox>(window, "ComposerSpeechSpeed");
            var pitch = Find<ComboBox>(window, "ComposerSpeechPitch");
            var preview = Find<Button>(window, "ComposerVoicePreview");
            await WaitUntilAsync(() => voices.Items.Count > 0 && speed.SelectedValue is int && pitch.SelectedValue is int && preview.IsVisible,
                () => "Composer speech settings and Preview did not become visible.");
            speed.SelectedValue = 3;
            pitch.SelectedValue = -3;
            using (var speech = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "speech-settings.json"))))
            {
                if (speech.RootElement.GetProperty("Speed").GetInt32() != 3 || speech.RootElement.GetProperty("Pitch").GetInt32() != -3)
                    throw new InvalidOperationException("Composer pitch and speed should persist independently.");
            }
            var presets = LocalVoiceSynthesis.Presets;
            if (presets.Count != 8 || presets.Select(voice => voice.Speaker).Distinct().Count() != 8 ||
                voices.Items.Count <= presets.Count)
                throw new InvalidOperationException("Composer should offer eight distinct local voices, Windows voices, and Preview.");

            voices.SelectedIndex = 0;
            RequireVoiceTuning(speed, pitch, 0, 0);
            speed.SelectedValue = -3;
            pitch.SelectedValue = 3;
            voices.SelectedIndex = 1;
            RequireVoiceTuning(speed, pitch, 0, 0);
            speed.SelectedValue = 6;
            pitch.SelectedValue = -6;
            voices.SelectedIndex = 0;
            RequireVoiceTuning(speed, pitch, -3, 3);
            voices.SelectedIndex = presets.Count;
            RequireVoiceTuning(speed, pitch, 3, -3);
            voices.SelectedIndex = 1;

            var reopenedSpeech = new VoiceMediaView(data, _ => { }, (_, _) => Task.FromResult<string?>(null),
                _ => throw new NotSupportedException(), new LocalVoiceSynthesis(runtime));
            var reopenedVoices = new ComboBox();
            var reopenedSpeed = new ComboBox { SelectedValuePath = "Value" };
            var reopenedPitch = new ComboBox { SelectedValuePath = "Value" };
            reopenedSpeech.LoadComposerPlaybackSettings(reopenedVoices, reopenedSpeed, reopenedPitch, new TextBlock());
            if (reopenedVoices.SelectedIndex != 1)
                throw new InvalidOperationException("Composer should restore the selected named voice after reopening settings.");
            RequireVoiceTuning(reopenedSpeed, reopenedPitch, 6, -6);
            Console.WriteLine("Composer offers eight distinct local voices, Windows fallback, and independent speed and pitch per named voice.");

            static void RequireVoiceTuning(ComboBox speedBox, ComboBox pitchBox, int expectedSpeed, int expectedPitch)
            {
                if (!Equals(speedBox.SelectedValue, expectedSpeed) || !Equals(pitchBox.SelectedValue, expectedPitch))
                    throw new InvalidOperationException("Composer should restore each selected voice's own speed and pitch.");
            }

            Click(Find<Button>(window, "RuntimeSettingsButton"));
            var autoRuntimeUpdate = Find<CheckBox>(window, "RuntimeAutoUpdateOption");
            var runtimeCadence = Find<ComboBox>(window, "RuntimeUpdateFrequencyOption");
            if (autoRuntimeUpdate.IsChecked != false || runtimeCadence.IsEnabled ||
                !Find<Button>(window, "CheckRuntimeUpdateButton").IsEnabled ||
                Find<Button>(window, "DownloadRuntimeUpdateButton").Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Runtime updates should start with manual checking and no download offer.");
            autoRuntimeUpdate.IsChecked = true;
            autoRuntimeUpdate.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, autoRuntimeUpdate));
            runtimeCadence.SelectedIndex = 1;
            using (var runtimePrefs = JsonDocument.Parse(File.ReadAllText(prefs)))
            {
                var desktop = runtimePrefs.RootElement.GetProperty("Desktop");
                if (!desktop.GetProperty("RuntimeAutoUpdate").GetBoolean() || !desktop.GetProperty("RuntimeUpdateMonthly").GetBoolean())
                    throw new InvalidOperationException("The automatic runtime update toggle and monthly cadence were not saved.");
            }
            autoRuntimeUpdate.IsChecked = false;
            autoRuntimeUpdate.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, autoRuntimeUpdate));
            Click(Find<Button>(window, "GeneralSettingsButton"));

            var defaultWasNo = false;
            _ = window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var prompt = Application.Current.Windows.OfType<MessagePrompt>().Single();
                var actions = Find<StackPanel>(prompt, "Actions");
                var no = actions.Children.OfType<Button>().Single(button => Equals(button.Content, "_No"));
                defaultWasNo = no.IsDefault;
                Click(no);
            }));
            if (MessagePrompt.Show(window, "Keep the current settings?", "Rounded dialog check",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.No || !defaultWasNo)
                throw new InvalidOperationException("The rounded prompt must preserve an explicit default and its button result.");

            Click(Find<Button>(window, "PluginsRailButton"));
            var pluginPanel = Find<ContentControl>(window, "PluginsPanel");
            Capture(pluginPanel, data, "plugins-normal");
            var pluginView = (PluginManagerView)pluginPanel.Content;
            var install = Find<Button>(pluginView, "InstallTextToolsButton");
            if (!install.IsVisible || !install.IsEnabled)
                throw new InvalidOperationException("A fresh Plugin Manager must offer a direct install.");
            Click(install);
            await WaitUntilAsync(() => Find<ListBox>(pluginView, "Installed").Items.Count == 1 && !install.IsEnabled,
                () => Find<TextBlock>(pluginView, "Message").Text);
            if (Find<TextBlock>(pluginView, "SelectedName").Text != "Text Tools")
                throw new InvalidOperationException("The installed starter should be selected in Plugin Manager.");
            Console.WriteLine("Plugin Manager installed its bundled tool through the Add a plugin section.");
            Click(Find<Button>(window, "SkillsRailButton"));
            var skillsPanel = Find<ContentControl>(window, "SkillsPanel");
            Capture(skillsPanel, data, "skills-normal");
            var skillView = (SkillsView)skillsPanel.Content;
            var editor = Find<TextBox>(skillView, "MarkdownEditor");
            var skillList = Find<ListBox>(skillView, "SkillList");
            var originalSelection = skillList.SelectedIndex;
            var otherSelection = originalSelection == 0 ? 1 : 0;
            editor.AppendText("\nUnsaved draft marker");
            void SwitchSkill(string buttonName)
            {
                var matched = false;
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var dialog = Application.Current.Windows.OfType<DeleteConfirmationDialog>().Single();
                    var keep = Find<Button>(dialog, "CancelButton");
                    var discard = Find<Button>(dialog, "DeleteButton");
                    matched = dialog.Title == "Unsaved skill" && Equals(keep.Content, "Keep editing") &&
                        keep.IsDefault && keep.IsCancel && Equals(discard.Content, "Discard changes");
                    Click(Find<Button>(dialog, buttonName));
                }));
                skillList.SelectedIndex = otherSelection;
                if (!matched)
                    throw new InvalidOperationException("The skill prompt must use the themed dialog with a safe default.");
            }

            SwitchSkill("CancelButton");
            if (skillList.SelectedIndex != originalSelection || !editor.Text.Contains("Unsaved draft marker", StringComparison.Ordinal))
                throw new InvalidOperationException("Keep editing must preserve the unsaved skill.");
            SwitchSkill("DeleteButton");
            if (skillList.SelectedIndex != otherSelection || editor.Text.Contains("Unsaved draft marker", StringComparison.Ordinal))
                throw new InvalidOperationException("Discard changes must open the newly selected skill.");
            window.Width = 760;
            Capture(Find<ContentControl>(window, "SkillsPanel"), data, "skills-compact");
            Click(Find<Button>(window, "PluginsRailButton"));
            Capture(Find<ContentControl>(window, "PluginsPanel"), data, "plugins-compact");
            Click(Find<Button>(window, "PermissionsSettingsButton"));
            Capture(Find<ContentControl>(window, "PermissionsPanel"), data, "permissions-compact");
            var permissions = (PermissionsView)Find<ContentControl>(window, "PermissionsPanel").Content;
            var soundToggle = Find<CheckBox>(permissions, "ReplySoundToggle");
            var soundVolume = Find<Slider>(permissions, "ReplySoundVolume");
            var fullAccessToggle = Find<CheckBox>(permissions, "FullAccessToggle");
            if (fullAccessToggle.IsChecked != false)
                throw new InvalidOperationException("Full access must default to off.");
            if (soundToggle.IsChecked != true || soundVolume.Value != 50)
                throw new InvalidOperationException("Missing notification preferences must load with the sound on at 50%.");
            soundVolume.Value = 25;
            soundToggle.IsChecked = false;
            soundToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, soundToggle));
            using (var saved = JsonDocument.Parse(File.ReadAllText(prefs)))
            {
                var settings = saved.RootElement.GetProperty("Desktop");
                if (settings.GetProperty("ReplyNotificationEnabled").GetBoolean() ||
                    settings.GetProperty("ReplyNotificationVolume").GetInt32() != 25 || soundVolume.IsEnabled)
                    throw new InvalidOperationException("Permissions must save both sound settings and disable volume while muted.");
            }
            Click(Find<Button>(window, "HomeButton"));
            void ShowProjectToolsOptions()
            {
                var paperclip = Find<Button>(window, "ComposerFilesButton");
                Click(paperclip);
                var item = paperclip.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Project tools…"));
                paperclip.ContextMenu.IsOpen = false;
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            }

            ShowProjectToolsOptions();
            var fillProject = window.Dispatcher.BeginInvoke(new Action(() =>
            {
                var dialog = Application.Current.Windows.OfType<ProjectDialog>().Single();
                Find<TextBox>(dialog, "ProjectNameInput").Text = "Project tools from composer";
                Click(Find<Button>(dialog, "SaveButton"));
            }));
            ClickMenu(window, "New project…");
            await fillProject;
            var created = store.ListProjects().Single(item => item.Name == "Project tools from composer");
            var workspacePages = Find<Grid>(window, "WorkspacePages");
            if (!workspacePages.Children.OfType<ProjectToolsView>().Any(view => view.ProjectId == created.Id && view.IsVisible))
                throw new InvalidOperationException("A project created from the composer menu should open its tools.");
            Click(Find<Button>(window, "HomeButton"));
            Click(Find<Button>(window, "ProjectPickerButton"));
            ClickMenu(window, "All chats");
            ShowProjectToolsOptions();
            ClickMenu(window, project.Name);
            if (window.EffectiveSystemPrompt(model)?.Contains(skill.Name, StringComparison.Ordinal) != true)
                throw new InvalidOperationException("The project default skill was not included in chat context.");

            var tools = workspacePages.Children.OfType<ProjectToolsView>().Single(view => view.ProjectId == project.Id);
            if (!tools.IsVisible)
                throw new InvalidOperationException("Choosing a project from the composer menu should open its tools.");
            Find<Expander>(tools, "ProposalForm").IsExpanded = true;
            var kinds = Find<ComboBox>(tools, "Kinds");
            kinds.SelectedIndex = 3;
            Find<TextBox>(tools, "TargetInput").Text = "fixture.txt";
            Find<TextBox>(tools, "ExpectedInput").Text = "Original";
            Find<TextBox>(tools, "ProposalInput").Text = "Reviewed";
            var create = FindButton(tools, "Queue proposal");
            Click(create);
            var queue = new ProjectToolQueue(data);
            await WaitUntilAsync(() => queue.List(project.Id) is [{ Status: ProjectToolStatus.Pending }] &&
                Find<Button>(tools, "ApproveOnce").IsEnabled, () => Find<TextBlock>(tools, "Status").Text);
            if (File.ReadAllText(file) != "Original text")
                throw new InvalidOperationException("A staged proposal wrote a file before approval.");
            Click(Find<Button>(tools, "ApproveOnce"));
            await WaitUntilAsync(() => queue.List(project.Id).First().Status == ProjectToolStatus.Completed &&
                Find<Button>(tools, "ReverseButton").IsEnabled,
                () => Find<TextBlock>(tools, "Status").Text + " · " + queue.List(project.Id).First().Result);
            if (File.ReadAllText(file) != "Reviewed text")
                throw new InvalidOperationException("The approved edit did not apply.");
            Click(Find<Button>(tools, "ReverseButton"));
            await WaitUntilAsync(() => queue.List(project.Id).First().Status == ProjectToolStatus.Pending &&
                Find<Button>(tools, "DenyButton").IsEnabled, () => Find<TextBlock>(tools, "Status").Text);
            Click(Find<Button>(tools, "DenyButton"));
            if (File.ReadAllText(file) != "Reviewed text" || queue.List(project.Id).First().Status != ProjectToolStatus.Denied)
                throw new InvalidOperationException("A denied reverse edit changed the file.");
            var conversation = store.ListProjectConversations(project.Id).Single();
            if (!store.ReadMessages(conversation.Id).Any(item => item.Text.Contains("Pending approval", StringComparison.Ordinal)) ||
                !store.ReadMessages(conversation.Id).Any(item => item.Text.Contains("Wrote fixture.txt", StringComparison.Ordinal)))
                throw new InvalidOperationException("The project chat did not retain the proposal and result.");

            kinds.SelectedIndex = 1;
            Find<TextBox>(tools, "TargetInput").Text = "fixture.txt";
            Click(create);
            var approveConversation = Find<Button>(tools, "ApproveConversation");
            await WaitUntilAsync(() => queue.List(project.Id).First().Status == ProjectToolStatus.Pending && approveConversation.IsEnabled,
                () => Find<TextBlock>(tools, "Status").Text);
            Click(approveConversation);
            await WaitUntilAsync(() => queue.List(project.Id).First().Status == ProjectToolStatus.Completed &&
                !approveConversation.IsEnabled && !tools.IsBusy, () => Find<TextBlock>(tools, "Status").Text);
            var approved = queue.List(project.Id).First();
            Click(create);
            await WaitUntilAsync(() => queue.List(project.Id).First() is { Status: ProjectToolStatus.Completed } repeated &&
                repeated.Id != approved.Id && !tools.IsBusy, () => Find<TextBlock>(tools, "Status").Text);
            Find<TextBox>(tools, "TargetInput").Text = "different.txt";
            Click(create);
            await WaitUntilAsync(() => queue.List(project.Id).First() is { Status: ProjectToolStatus.Pending, Target: "different.txt" } &&
                !tools.IsBusy, () => Find<TextBlock>(tools, "Status").Text);
            Click(Find<Button>(tools, "DenyButton"));

            Click(Find<Button>(window, "PermissionsSettingsButton"));
            void SetFullAccess(bool enabled)
            {
                fullAccessToggle.IsChecked = enabled;
                fullAccessToggle.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, fullAccessToggle));
                if (new ProjectPermissionStore(data).IsFullAccessEnabled != enabled)
                    throw new InvalidOperationException("The Full access switch did not save its value.");
            }
            SetFullAccess(true);
            Click(Find<Button>(window, "HomeButton"));
            Click(Find<Button>(window, "ProjectPickerButton"));
            ClickMenu(window, "Project tools");
            var outside = Path.Combine(data, "outside-project.txt");
            File.WriteAllText(outside, "Full access fixture outside the project.");
            kinds.SelectedIndex = 1;
            Find<TextBox>(tools, "TargetInput").Text = outside;
            Click(create);
            await WaitUntilAsync(() => queue.List(project.Id).First() is
                { Status: ProjectToolStatus.Completed, Kind: ProjectToolKind.Read, FullAccess: true, Result: "Full access fixture outside the project." } &&
                !tools.IsBusy, () => Find<TextBlock>(tools, "Status").Text + " · " + queue.List(project.Id).First().Result);

            kinds.SelectedIndex = 6;
            Find<TextBox>(tools, "TargetInput").Text = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Find<TextBox>(tools, "ProposalInput").Text = "/d\n/c\necho FullAccessFixture";
            Click(create);
            await WaitUntilAsync(() => queue.List(project.Id).First() is
                { Status: ProjectToolStatus.Completed, Kind: ProjectToolKind.Command, FullAccess: true } command &&
                command.Result.Contains("FullAccessFixture", StringComparison.Ordinal) && !tools.IsBusy,
                () => Find<TextBlock>(tools, "Status").Text + " · " + queue.List(project.Id).First().Result);
            if (new ProjectPermissionStore(data).Grants().Count != 0)
                throw new InvalidOperationException("Full access must not leave behind project grants.");

            Click(Find<Button>(window, "PermissionsSettingsButton"));
            SetFullAccess(false);
            Click(Find<Button>(window, "HomeButton"));
            Click(Find<Button>(window, "ProjectPickerButton"));
            ClickMenu(window, "Project tools");
            kinds.SelectedIndex = 1;
            Find<TextBox>(tools, "TargetInput").Text = outside;
            Click(create);
            await WaitUntilAsync(() => queue.List(project.Id).First() is
                { Status: ProjectToolStatus.Pending, Kind: ProjectToolKind.Read, FullAccess: false } pending &&
                pending.Target == outside && !tools.IsBusy, () => Find<TextBlock>(tools, "Status").Text);
            Click(Find<Button>(tools, "DenyButton"));

            Click(Find<Button>(window, "ProjectPickerButton"));
            ClickMenu(window, "Team Workspace");
            var teamView = Find<Grid>(window, "WorkspacePages").Children.OfType<TeamWorkspaceView>().Single();
            var sample = approved with { ChatId = null, TeamRunId = Guid.NewGuid(), Status = ProjectToolStatus.Pending, Result = "" };
            var role = new TeamRole(Guid.NewGuid(), "Reviewer", "", "", false, true);
            var review = teamView.ReviewToolAsync(role, sample, default);
            var card = Find<Border>(teamView, "ToolApprovalCard");
            if (card.Visibility != Visibility.Visible || review.IsCompleted)
                throw new InvalidOperationException("Team Workspace must present a live approval before returning a decision.");
            Click(FindButton(teamView, "Approve for this team run"));
            if (await review != ScopedToolDecision.ApproveForScope || card.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The team-run approval did not resolve the card.");
            using var stopReview = new CancellationTokenSource();
            review = teamView.ReviewToolAsync(role, sample, stopReview.Token);
            stopReview.Cancel();
            try { await review; throw new InvalidOperationException("Stop must cancel a pending team approval."); }
            catch (OperationCanceledException) when (stopReview.IsCancellationRequested) { }
            if (card.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("A canceled team approval is still visible.");

            Click(Find<Button>(window, "HomeButton"));
            Find<TextBox>(window, "Composer").Text = "Reply with a brief one-line greeting.";
            await window.SendAsync();
            var loaded = (LlamaWorker?)typeof(MainWindow).GetField("worker", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window);
            if (loaded is null || loaded.ContextSize < 6144)
                throw new InvalidOperationException("The loaded worker must report at least the saved 6,144-token context floor.");
            if (store.ReadMessages(conversation.Id).Last() is not { Status: ReplyStatus.Completed } reply ||
                !new ProjectSkillSettings(data).ReadUses(conversation.Id).Any(use => use.ReplyId == reply.Id &&
                    use.Name == skill.Name && use.Version == skill.Version))
                throw new InvalidOperationException("The local model did not save a completed reply with the applied skill version.");
            Click(Find<Button>(window, "ModelLibrarySettingsButton"));
            var agentLibrary = (ModelLibraryView)Find<ContentControl>(window, "ModelLibraryPanel").Content;
            Find<TabControl>(agentLibrary, "ModelTabs").SelectedItem = Find<TabItem>(agentLibrary, "ChatModelsTab");
            var agentConfigButton = Find<Button>(agentLibrary, "ChatAgentConfig");
            if (!agentConfigButton.IsEnabled)
                throw new InvalidOperationException("The selected chat model should have an Agent config shortcut.");
            var agentPath = window.AgentConfigPath(model);
            Directory.CreateDirectory(Path.GetDirectoryName(agentPath)!);
            File.WriteAllText(agentPath, "instructions = '''\nPrefer concrete examples when helpful.\n'''\n");
            if (window.EffectiveSystemPrompt(model)?.Contains("Prefer concrete examples when helpful.", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("The selected model's TOML instructions should be reflected in its chat prompt.");
            Click(Find<Button>(window, "ChatSettingsButton"));
            memoryOption.IsChecked = true;
            memoryOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, memoryOption));
            toolMemoryOption.IsChecked = true;
            toolMemoryOption.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent, toolMemoryOption));
            Click(Find<Button>(window, "HomeButton"));
            Find<TextBox>(window, "Composer").Text = "Please remember this for future conversations: I prefer bamboo knitting needles.";
            await window.SendAsync();
            var learned = new ChatPersonalizationStore(data).Entries
                .Any(entry => entry.ProjectId == project.Id && entry.Text.Contains("bamboo", StringComparison.OrdinalIgnoreCase));
            if (!learned)
                throw new InvalidOperationException("The local model should learn a stated preference and store it in the correct project.");
            Console.WriteLine("Pass 6 desktop navigation, real skill-assisted chat, conversation approval, team approval, staged edit review and denial passed.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static async Task CheckLocalProfileAsync(MainWindow window, string preferences, string scratch)
    {
        Click(Find<Button>(window, "ProfileMenuButton"));
        var profileMenu = (ContextMenu)window.FindResource("ProfileMenu");
        var entry = profileMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Settings"));
        entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, entry));
        Click(Find<Button>(window, "ProfileSettingsButton"));
        var displayPhoto = Find<System.Windows.Shapes.Ellipse>(window, "ProfileDisplayPhoto");
        var railPhoto = Find<System.Windows.Shapes.Ellipse>(window, "ProfileRailPhoto");
        if (displayPhoto.IsVisible || railPhoto.IsVisible)
            throw new InvalidOperationException("A new local profile must start with the default photo.");

        var picker = Find<DatePicker>(window, "ProfileBirthDatePicker");
        await WaitUntilAsync(() => picker.IsLoaded && picker.IsVisible, () => "The profile date picker did not load.");
        picker.IsDropDownOpen = true;
        await WaitUntilAsync(() => picker.Template.FindName("PART_Popup", picker) is
            System.Windows.Controls.Primitives.Popup { IsOpen: true, Child: Calendar },
            () => "The birth date calendar did not open.");
        var popup = (System.Windows.Controls.Primitives.Popup)picker.Template.FindName("PART_Popup", picker);
        var calendar = (Calendar)popup.Child;
        var selectedDate = DateTime.Today.AddYears(-17);
        calendar.SelectedDate = selectedDate;
        picker.IsDropDownOpen = false;
        var age = Find<TextBlock>(window, "ProfileAgeStatus");
        if (age.Text != "Under 18")
            throw new InvalidOperationException("The age range did not update after selecting a date.");

        var name = Find<TextBox>(window, "ProfileNameInput");
        var username = Find<TextBox>(window, "ProfileUsernameInput");
        name.Text = "Profile fixture";
        username.Text = "local-profile";
        Click(Find<Button>(window, "SaveProfileButton"));
        var mask = Find<TextBox>(window, "ProfileBirthDateMask");
        var persisted = File.ReadAllText(preferences);
        using var json = JsonDocument.Parse(persisted);
        if (!mask.IsVisible || mask.Text != "******" || picker.IsVisible || picker.SelectedDate is not null ||
            age.Text != "Under 18" || persisted.Contains(selectedDate.ToString("yyyy-MM-dd"), StringComparison.Ordinal) ||
            json.RootElement.GetProperty("ProtectedProfileBirthDate").GetString() is not { Length: > 0 } ||
            json.RootElement.GetProperty("ProfileUsername").GetString() != "local-profile")
            throw new InvalidOperationException($"Profile save must mask and protect the date. {Find<TextBlock>(window, "ProfileStatus").Text}");
        username.Text = "sh!t";
        Click(Find<Button>(window, "SaveProfileButton"));
        if (Find<TextBlock>(window, "ProfileStatus").Text != "Choose a nickname without profanity." ||
            File.ReadAllText(preferences) != persisted)
            throw new InvalidOperationException("A profanity username must be rejected without replacing the previously saved profile.");
        username.Text = "local-profile";
        Capture(Find<Grid>(window, "WindowLayout"), scratch, "profile-masked");

        var photoPath = Path.Combine(scratch, "profile-fixture.png");
        var photo = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 130, 70, 180, 255, 140, 70, 180, 255, 130, 80, 180, 255, 140, 80, 180, 255 }, 8);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(photo));
        using (var output = File.Create(photoPath))
            png.Save(output);
        window.SaveProfilePhoto(photoPath);
        if (!displayPhoto.IsVisible || !railPhoto.IsVisible || !File.Exists(Path.Combine(scratch, "profile-photo.png")))
            throw new InvalidOperationException("The chosen photo must update the profile and rail and save a local copy.");
        Click(Find<Button>(window, "ResetProfilePhotoButton"));
        if (displayPhoto.IsVisible || File.Exists(Path.Combine(scratch, "profile-photo.png")))
            throw new InvalidOperationException("Use default must restore the profile placeholder.");

        Click(Find<Button>(window, "ChangeBirthDateButton"));
        if (!picker.IsVisible || mask.IsVisible || picker.SelectedDate is not null || picker.Text.Length != 0)
            throw new InvalidOperationException("Editing must open an empty picker without revealing the saved date.");
        picker.SelectedDate = DateTime.Today.AddYears(-18);
        picker.IsDropDownOpen = false;
        Click(Find<Button>(window, "SaveProfileButton"));
        if (age.Text != "18 and over" || !mask.IsVisible)
            throw new InvalidOperationException("Saving an updated date must refresh the age range and restore the mask.");
        Console.WriteLine("Local profile calendar, protected masking, age threshold and photo changes passed.");
    }

    private static T Find<T>(FrameworkElement parent, string name) where T : FrameworkElement =>
        parent.FindName(name) is T value ? value : throw new InvalidOperationException($"Missing control {name}.");

    private static void ClickMenu(MainWindow window, string name)
    {
        var menu = (ContextMenu)typeof(MainWindow).GetField("historyMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var item = menu.Items.OfType<MenuItem>().Single(value => Equals(value.Header, name));
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static Button FindButton(DependencyObject root, string label)
    {
        if (root is Button button && Equals(button.Content, label))
            return button;
        foreach (var item in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            try { return FindButton(item, label); }
            catch (InvalidOperationException) { }
        }
        throw new InvalidOperationException($"Missing button {label}.");
    }

    private static void Capture(FrameworkElement content, string directory, string name)
    {
        content.UpdateLayout();
        var width = (int)Math.Ceiling(content.ActualWidth);
        var height = (int)Math.Ceiling(content.ActualHeight);
        if (!content.IsVisible || width < 360 || height < 360)
            throw new InvalidOperationException($"The {name} page did not lay out at the test window size.");
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var bounds = new Rect(0, 0, width, height);
            context.DrawRectangle((Brush)content.FindResource("Page"), null, bounds);
            context.DrawRectangle(new VisualBrush(content)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = bounds,
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top
            }, null, bounds);
        }
        bitmap.Render(drawing);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(directory, name + ".png"));
        png.Save(output);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, Func<string> status)
    {
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException(status());
    }
}
