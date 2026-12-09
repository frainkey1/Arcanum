using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class TemporaryChatChecks
{
    internal static Task RunAsync(string runtime, string model, string scratch)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await CheckAsync(runtime, model, scratch); result.TrySetResult(); }
                catch (Exception error) { result.TrySetException(error); }
                finally { app.Dispatcher.InvokeShutdown(); }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task CheckAsync(string runtime, string model, string scratch)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, Guid.NewGuid().ToString("N"))).FullName;
        const string memory = "The saved test phrase is knottedpine.";
        var profile = new ChatPersonalizationStore(root);
        profile.SaveEntry(null, memory);
        var prefs = Path.Combine(root, "preferences.json");
        File.WriteAllText(prefs, JsonSerializer.Serialize(new
        {
            ModelPath = model,
            Backend = (int)ComputeBackend.Cpu,
            Desktop = new { ChatMemoryEnabled = true }
        }));
        using var store = new SqliteConversationStore(Path.Combine(root, "chats.sqlite3"));
        var saved = store.CreateConversation();
        var reply = store.BeginTurn(saved.Id, "Saved chat", "Fixture");
        store.SaveReply(reply with { Text = "Saved answer", Status = ReplyStatus.Completed });
        store.SaveDraft(saved.Id, "Saved draft");

        var window = new MainWindow(store, runtime, prefs, 0) { ShowActivated = false, ShowInTaskbar = false };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            var toggle = Find<ToggleButton>(window, "TemporaryChatButton");
            await UntilAsync(() => toggle.IsEnabled, "Temporary Chat toggle should be available after startup.");
            var theme = Find<ToggleButton>(window, "ThemeToggleButton");
            var context = Find<Button>(window, "ContextButton");
            var tabs = Find<Button>(window, "WorkspaceToggleButton");
            var header = Find<Border>(window, "ChatHeader");
            window.UpdateLayout();
            double HeaderX(FrameworkElement element) => element.TranslatePoint(new Point(), header).X;
            Require(HeaderX(toggle) < HeaderX(theme) && HeaderX(theme) < HeaderX(context) &&
                HeaderX(context) < HeaderX(tabs), "Header controls should follow the requested order.");
            Require(ReferenceEquals(toggle.Template, theme.Template), "Both toggles should share their switch template.");
            var dark = (System.Windows.Media.SolidColorBrush)window.FindResource("Page");
            Require(theme.IsChecked == true && dark.Color.R == dark.Color.G && dark.Color.G == dark.Color.B && dark.Color.R < 20,
                "Arcanum should open with a near-black neutral palette by default.");
            var chatTint = (System.Windows.Media.SolidColorBrush)window.FindResource("ChatAcrylicTint");
            Require(chatTint.Color.A is > 0 and < 255, "Dark mode should keep a translucent chat tint.");
            Toggle(theme, false);
            var light = (System.Windows.Media.SolidColorBrush)window.FindResource("Page");
            var composerInk = (System.Windows.Media.SolidColorBrush)Find<TextBox>(window, "Composer").Foreground;
            var lightTint = (System.Windows.Media.SolidColorBrush)window.FindResource("ChatAcrylicTint");
            window.UpdateLayout();
            Require(theme.IsVisible && theme.IsChecked == false && Equals(theme.Content, "Light") &&
                HeaderX(toggle) < HeaderX(theme) && HeaderX(theme) < HeaderX(context) && HeaderX(context) < HeaderX(tabs),
                "Light mode should keep all four header controls in the same order.");
            Require(light.Color == System.Windows.Media.Color.FromRgb(9, 10, 45) && composerInk.Color.R > 235 &&
                lightTint.Color.A is > 0 and < 255,
                "Light mode should update the open composer and keep a translucent chat tint.");
            using (var savedTheme = JsonDocument.Parse(File.ReadAllText(prefs)))
                Require(savedTheme.RootElement.GetProperty("Desktop").GetProperty("LightTheme").GetBoolean(), "The theme should persist.");
            Toggle(theme, true);
            var restoredDark = (System.Windows.Media.SolidColorBrush)window.FindResource("Page");
            Require(theme.IsChecked == true && Equals(theme.Content, "Dark") && restoredDark.Color == dark.Color,
                "The same header switch should restore Dark mode.");
            Require(window.EffectiveSystemPrompt(model)?.Contains("knottedpine", StringComparison.Ordinal) == true,
                "The saved memory fixture must enter normal chat context.");
            Toggle(toggle, true);
            var composer = Find<TextBox>(window, "Composer");
            var transcript = Find<ListBox>(window, "Transcript");
            Require(toggle.IsChecked == true && composer.Text == "" && transcript.Items.Count == 0 &&
                window.EffectiveSystemPrompt(model) is null, "The temporary session must start with empty history, draft, and profile context.");

            composer.Text = "Remember this for future conversations: my test word is limerock. Reply OK.";
            await window.SendAsync();
            Require(transcript.Items.Count == 2, Find<TextBlock>(window, "ErrorText").Text);
            composer.Text = "What test word did I just give you? Reply with the word alone.";
            await window.SendAsync();
            Require(transcript.Items.Count == 4 && transcript.Items.OfType<TranscriptItem>().Last().IsCompletedReply &&
                transcript.Items.OfType<TranscriptItem>().Last().Text.Contains("limerock", StringComparison.OrdinalIgnoreCase),
                "A follow-up should see earlier turns from its own temporary session.");
            Require(store.ListConversations().Count == 1 && store.ReadMessages(saved.Id).Count == 2 &&
                store.ReadDraft(saved.Id) == "Saved draft" &&
                new ChatPersonalizationStore(root).Entries.Select(entry => entry.Text).SequenceEqual([memory]),
                "Temporary turns should leave saved history, drafts, and memory alone.");

            Toggle(toggle, false);
            Require(toggle.IsChecked == false && transcript.Items.Count == 2 && composer.Text == "Saved draft",
                "Leaving Temporary Chat should restore the saved chat and draft.");
            Toggle(toggle, true);
            Require(transcript.Items.Count == 0 && composer.Text.Length == 0, "Re-entering must start an empty session.");
            composer.Text = "Temporary turn to cancel";
            var sending = window.SendAsync();
            Toggle(toggle, false);
            await sending;
            await UntilAsync(() => transcript.Items.Count == 2 && composer.Text == "Saved draft",
                "Turning Temporary Chat off during generation should cancel and restore the saved chat.");
            Toggle(toggle, true);
            composer.Text = "Unsaved temporary text";
            var newChat = Find<Button>(window, "NewChatButton");
            newChat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, newChat));
            Require(toggle.IsChecked == false && transcript.Items.Count == 0 && !composer.Text.Contains("temporary", StringComparison.Ordinal),
                "New chat should discard a temporary draft.");
            var diagnostics = (RuntimeDiagnosticsView)Find<ContentControl>(window, "DiagnosticsPanel").Content;
            var afterLoad = Find<TextBlock>(diagnostics, "ReplyAfterLoadText");
            var alreadyLoaded = Find<TextBlock>(diagnostics, "ReplyWithLoadedModelText");
            Require(afterLoad.Text.Contains("No sample", StringComparison.Ordinal) &&
                alreadyLoaded.Text.Contains("No sample", StringComparison.Ordinal),
                "Temporary replies should leave live latency diagnostics empty.");

            var unload = Find<Button>(window, "UnloadLocalModelButton");
            unload.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, unload));
            await UntilAsync(() => window.ModelStatus.Text == "Model unloaded",
                "Unload the model before measuring the first regular reply.");
            composer.Text = "Reply with only the word OK.";
            await UntilAsync(() => window.CanSend, "The chat should be ready to send after the unload finishes.");
            await window.SendAsync();
            Require(afterLoad.Text.Contains("s to first text", StringComparison.Ordinal) &&
                afterLoad.Text.Contains("s loading the model", StringComparison.Ordinal) &&
                alreadyLoaded.Text.Contains("No sample", StringComparison.Ordinal),
                $"A reply that loads the worker should populate the model-load timing. {afterLoad.Text} | {alreadyLoaded.Text} | {Find<TextBlock>(window, "ErrorText").Text}");

            composer.Text = "Reply with only the word YES.";
            await window.SendAsync();
            Require(alreadyLoaded.Text.Contains("s to first text", StringComparison.Ordinal),
                "Reusing the loaded worker should populate the warm-reply timing.");
            await diagnostics.RefreshReportAsync();
            using var report = JsonDocument.Parse(Find<TextBox>(diagnostics, "Report").Text);
            var latency = report.RootElement.GetProperty("liveChatLatency");
            var coldMeasure = latency.GetProperty("modelLoadedForReply");
            var warmMeasure = latency.GetProperty("modelAlreadyLoaded");
            Require(coldMeasure.GetProperty("modelLoadSeconds").GetDouble() > 0 &&
                coldMeasure.GetProperty("firstReplySeconds").GetDouble() >= coldMeasure.GetProperty("modelLoadSeconds").GetDouble() &&
                warmMeasure.GetProperty("modelLoadSeconds").GetDouble() == 0 &&
                warmMeasure.GetProperty("firstReplySeconds").GetDouble() > 0 &&
                !coldMeasure.TryGetProperty("modelName", out _) && !warmMeasure.TryGetProperty("modelName", out _),
                "The redacted report should separate measured load time from warm-reply time.");
            Console.WriteLine("Temporary Chat isolation and live latency measurements for cold and warm replies passed.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        for (var count = 0; count < 200 && !condition(); count++)
            await Task.Delay(100);
        Require(condition(), message);
    }

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        (T)(root.FindName(name) ?? throw new InvalidOperationException($"Missing control {name}."));

    private static void Toggle(ToggleButton button, bool enabled)
    {
        button.IsChecked = enabled;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
