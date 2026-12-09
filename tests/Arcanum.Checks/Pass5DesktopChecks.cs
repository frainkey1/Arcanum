using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class Pass5DesktopChecks
{
    public static Task RunAsync(string runtime, string chatModel, string visionFixture, string scratch, bool composerVideo = false)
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
                    if (composerVideo)
                        await ExerciseComposerVideoAsync(runtime, visionFixture, scratch);
                    else
                        await ExerciseAsync(runtime, chatModel, visionFixture, scratch);
                    completion.TrySetResult();
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
                finally
                {
                    app.Dispatcher.InvokeShutdown();
                }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task ExerciseComposerVideoAsync(string runtime, string video, string scratch)
    {
        var directory = Path.Combine(scratch, $"composer-video-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new SqliteConversationStore(Path.Combine(directory, "chat.sqlite3"));
        var prefs = Path.Combine(directory, "preferences.json");
        File.WriteAllText(prefs, """{"AutoBackend":false}""");
        File.WriteAllText(Path.Combine(directory, "vision-settings.json"), JsonSerializer.Serialize(new
        {
            Version = 1,
            Model = Path.Combine(runtime, "vision", "SmolVLM-256M-Instruct-Q8_0.gguf"),
            Projector = Path.Combine(runtime, "vision", "mmproj-SmolVLM-256M-Instruct-Q8_0.gguf")
        }));
        var window = new MainWindow(store, runtime, prefs, 0);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.Show();
            var composer = Get<TextBox>(window, "Composer");
            var attachment = Get<DockPanel>(window, "ComposerVideoAttachment");
            var question = "What color is the square? Answer in one word.";
            composer.Text = question;
            await window.ReviewChatFileAsync(video);
            Require(attachment.IsVisible && window.CanSend && composer.Text == question,
                "Selecting a video should attach it to the draft without changing the question.");
            Click(Get<Button>(window, "SendComposerVideoButton"));
            await UntilAsync(() => !attachment.IsVisible || Get<TextBlock>(window, "ErrorText").Text.Length > 0,
                () => Get<TextBlock>(window, "ChatStatus").Text);
            Require(!attachment.IsVisible, Get<TextBlock>(window, "ErrorText").Text);
            var messages = store.ReadMessages(store.ListConversations().Single().Id);
            Require(messages.Count == 2 && messages[0].Text.Contains(question, StringComparison.Ordinal) &&
                messages[0].Text.Contains(Path.GetFileName(video), StringComparison.Ordinal) &&
                messages[1].Status == Arcanum.Core.ReplyStatus.Completed &&
                messages[1].Text.Contains("blue", StringComparison.OrdinalIgnoreCase),
                "The local vision answer should identify the blue square in the same chat.");
            Console.WriteLine("Composer video attachment, one-step Send and saved vision answer passed.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task ExerciseAsync(string runtime, string chatModel, string visionFixture, string scratch)
    {
        var directory = Path.Combine(scratch, $"media-desktop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new SqliteConversationStore(Path.Combine(directory, "chat.sqlite3"));
        var prefs = Path.Combine(directory, "preferences.json");
        var projector = Path.Combine(visionFixture, "mmproj-SmolVLM-256M-Instruct-Q8_0.gguf");
        var visionModel = Path.GetFullPath(Path.Combine(visionFixture, "SmolVLM-256M-Instruct-Q8_0.gguf"));
        var picture = Path.Combine(visionFixture, "blue-square.png");
        File.WriteAllText(prefs, JsonSerializer.Serialize(new { ModelPath = chatModel, AutoBackend = true }));
        File.WriteAllText(Path.Combine(directory, "vision-settings.json"),
            JsonSerializer.Serialize(new { Version = 1, Model = visionModel, Projector = projector }));
        File.WriteAllText(Path.Combine(directory, "speech-settings.json"),
            JsonSerializer.Serialize(new { PackPath = Path.Combine(runtime, "speech", "v1.8.2"), Language = "en" }));

        var window = new MainWindow(store, runtime, prefs, 0);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            window.Show();
            Click(Get<Button>(window, "ModelLibrarySettingsButton"));
            var library = (ModelLibraryView)Get<ContentControl>(window, "ModelLibraryPanel").Content;
            Get<TabControl>(library, "ModelTabs").SelectedItem = Get<TabItem>(library, "ChatModelsTab");
            var visionPicker = Get<Button>(library, "ChatVisionPicker");
            await UntilAsync(() => visionPicker.IsVisible && visionPicker.IsEnabled, () => "Model Library should enable the Vision picker.");
            Require(Equals(visionPicker.Content, Path.GetFileName(visionModel)) &&
                Equals(Get<Button>(library, "ChatProjectorPicker").Content, Path.GetFileName(projector)),
                "Model Library should show the saved vision model and projector before opening the Vision workspace.");
            Click(visionPicker);
            var folder = visionPicker.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Open model folder"));
            Require(Equals(folder.ToolTip, Path.GetDirectoryName(visionModel)),
                "The Vision picker should offer the saved model's containing folder.");
            visionPicker.ContextMenu.IsOpen = false;
            Click(Get<Button>(window, "HomeButton"));
            var modelStatus = window.ModelStatus;
            await UntilAsync(() => modelStatus.Text.EndsWith("Ready", StringComparison.Ordinal), () => modelStatus.Text);
            Require(Get<Button>(window, "DictateButton") is { IsVisible: true, IsEnabled: true } &&
                Get<Button>(window, "VoiceChatButton") is { IsVisible: true, IsEnabled: true },
                "Dictation and voice chat should be available directly in the composer.");
            var menuButton = Get<Button>(window, "MediaMenuButton");
            Click(menuButton);
            Require(menuButton.ContextMenu.IsOpen, "Composer should open the media menu.");
            var visionItem = menuButton.ContextMenu.Items.OfType<MenuItem>()
                .Single(item => item.Header as string == "Images, video and capture");
            visionItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, visionItem));
            menuButton.ContextMenu.IsOpen = false;
            var tabs = Get<Grid>(window, "WorkspacePages").Children.OfType<TabControl>().Single();
            var media = (VisionMediaView)((TabItem)tabs.SelectedItem).Content;
            await media.PreviewImageAsync(picture);

            var draft = Get<TextBox>(window, "Composer");
            draft.Text = "Keep this typed draft.";
            var ask = Get<TextBox>(media, "Question");
            var analyze = Get<Button>(media, "AnalyzeButton");
            var cancel = Get<Button>(media, "StopButton");
            var status = Get<TextBlock>(media, "Status");
            ask.Text = "What color is the square on the white background? Answer with one word.";
            Click(analyze);
            await UntilAsync(() => cancel.IsEnabled && !window.CanSend,
                () => $"Media inference must reserve the model runtime. {status.Text}");
            window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window),
                Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await UntilAsync(() => status.Text.Contains("cancelled", StringComparison.OrdinalIgnoreCase), () => status.Text);
            Require(draft.Text == "Keep this typed draft.", "Cancelling a media job must preserve the draft.");

            Click(analyze);
            var use = Get<Button>(media, "UseInChat");
            await UntilAsync(() => use.IsEnabled, () => status.Text);
            Require(Get<TextBox>(media, "Answer").Text.Contains("blue", StringComparison.OrdinalIgnoreCase),
                "The bundled projector and vision GGUF should identify the blue square.");
            Click(use);
            Require(draft.Text.StartsWith("Keep this typed draft.", StringComparison.Ordinal) &&
                draft.Text.Contains("blue", StringComparison.OrdinalIgnoreCase), "Use in chat should append the reviewed result.");
            if (File.Exists(Path.Combine(visionFixture, "blue-square-with-speech.mp4")))
            {
                await media.PreviewVideoAsync(Path.Combine(visionFixture, "blue-square-with-speech.mp4"));
                Require(Get<TextBlock>(media, "Status").Text.Contains("sampled frames", StringComparison.Ordinal),
                    "Video should show sampled frames for review.");
                Click(analyze);
                await UntilAsync(() => use.IsEnabled, () => status.Text);
                var videoTranscript = Get<TextBox>(media, "Transcript").Text;
                Require(videoTranscript.Contains("00:00:", StringComparison.Ordinal) &&
                    videoTranscript.Contains("Americans", StringComparison.OrdinalIgnoreCase),
                    "Video analysis must include speech and its source timestamps.");
                Require(Get<TextBox>(media, "Answer").Text.Contains("blue", StringComparison.OrdinalIgnoreCase),
                    "The reviewed video fixture contains a blue square.");
                Console.WriteLine("Video frame previews, timestamped audio transcription, and visual question passed.");
            }
            await UntilAsync(() => window.CanSend, () => modelStatus.Text);
            draft.Text = "Say hello in one word.";
            var textTurn = window.SendAsync();
            await UntilAsync(() => store.ListConversations().FirstOrDefault() is { } chat &&
                store.ReadMessages(chat.Id).LastOrDefault() is { Status: Arcanum.Core.ReplyStatus.Completed, Text.Length: > 0 },
                () => "Text chat did not resume after the media job.");
            await textTurn;
            Click(Get<Button>(window, "DevicesSettingsButton"));
            Require(Get<ScrollViewer>(window, "DevicesSettingsView").IsVisible &&
                Get<StackPanel>(window, "DeviceSettingsHost").Children.Count == 2, "Device defaults should be reachable in Settings.");
            Click(Get<Button>(window, "HomeButton"));

            Click(menuButton);
            var voiceItem = menuButton.ContextMenu.Items.OfType<MenuItem>().Single(item => item.Header as string == "Voice and audio");
            voiceItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, voiceItem));
            menuButton.ContextMenu.IsOpen = false;
            var voice = (VoiceMediaView)((TabItem)tabs.SelectedItem).Content;
            draft.Text = "Keep this second typed draft.";
            var spokenPrompt = SpeechTranscript.Parse("""
                {"transcription":[{"offsets":{"from":0,"to":1000},"text":"Say hello."}]}
                """);
            await voice.DeliverRecordingAsync(spokenPrompt, ComposerVoiceMode.Dictation, false, CancellationToken.None);
            Require(draft.Text.StartsWith("Keep this second typed draft.", StringComparison.Ordinal) &&
                draft.Text.EndsWith("Say hello.", StringComparison.Ordinal) &&
                store.ReadMessages(store.ListConversations().First().Id).Count == 2,
                "Dictation should add editable text and wait for the user to send.");
            draft.Text = "Keep this second typed draft.";
            Get<TextBox>(voice, "Transcript").Text = "Original media transcript";
            try
            {
                await voice.DeliverRecordingAsync(spokenPrompt, ComposerVoiceMode.Conversation, false, CancellationToken.None);
            }
            catch (InvalidOperationException) when (store.ReadMessages(store.ListConversations().First().Id).Count == 4)
            {
                // This test also runs on machines without an installed Windows voice.
            }
            Require(Get<TextBox>(voice, "Transcript").Text == "Original media transcript",
                "Composer voice should leave the separate audio transcript intact.");
            await UntilAsync(() => store.ListConversations().FirstOrDefault() is { } chat &&
                store.ReadMessages(chat.Id).Count == 4 && window.CanSend,
                () => Get<TextBlock>(voice, "VoiceStatus").Text);
            Require(draft.Text == "Keep this second typed draft.", "Sending a voice turn must preserve the typed draft.");
            voice.StopCurrentActivity();
            Get<TextBox>(voice, "Transcript").Text = "Say hello again.";
            Click(Get<Button>(voice, "AskButton"));
            await UntilAsync(() => store.ReadMessages(store.ListConversations().First().Id).Count == 6 &&
                window.CanSend, () => Get<TextBlock>(voice, "VoiceStatus").Text);
            voice.StopCurrentActivity();
            Require(draft.Text == "Keep this second typed draft.", "The separate media voice tool should still preserve the draft.");
            Console.WriteLine("Desktop composer dictation, voice replies in the same chat, and typed draft preservation passed. Media menu, Devices settings, local vision, cancellation and chat recovery passed.");

            if (Environment.GetEnvironmentVariable("ARCANUM_MEDIA_IMAGE_MODEL") is { } imageCheckpoint)
            {
                Click(menuButton);
                var generateItem = menuButton.ContextMenu.Items.OfType<MenuItem>()
                    .Single(item => item.Header as string == "Generate images or video");
                generateItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, generateItem));
                menuButton.ContextMenu.IsOpen = false;
                var generation = (GenerateMediaView)((TabItem)tabs.SelectedItem).Content;
                var turn = store.ReadMessages(store.ListConversations().First().Id).Last().Id;
                Get<TextBox>(generation, "WorkerPath").Text = Path.Combine(runtime, "diffusion", "sd-cli.exe");
                Get<TextBox>(generation, "ImageCheckpoint").Text = imageCheckpoint;
                Get<TextBox>(generation, "PromptInput").Text = "A red lighthouse over a calm sea at dawn";
                Click(Get<Button>(generation, "GenerateButton"));
                await UntilAsync(() => Get<Button>(generation, "ExportButton").IsEnabled,
                    () => Get<TextBlock>(generation, "JobStatus").Text + " " + Get<TextBlock>(generation, "SelectedJobStatus").Text);
                Require(generation.HasResultFor(turn) && window.CanSend,
                    "A generation request should release the runtime and attach the result to the originating turn.");
                var reopened = new GenerateMediaView(directory,
                    _ => throw new InvalidOperationException("Reopening a generated result should not start a worker."));
                Require(reopened.ShowResultFor(turn) && Get<Button>(reopened, "ExportButton").IsEnabled,
                    "A fresh inspector should reopen the persisted result by the original turn.");
                await reopened.StopAsync();
                Console.WriteLine("Real image generation through the WPF inspector, runtime release, and saved result reopening passed.");
            }
            await CheckWindowCaptureAsync();
            Console.WriteLine("Window picker discovered a separate WinForms fixture and captured its blue client area.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    internal static void RunCaptureFixture(string title)
    {
        var thread = new Thread(() =>
        {
            using var form = new System.Windows.Forms.Form
            {
                Width = 300,
                Height = 220,
                BackColor = System.Drawing.Color.Blue
            };
            form.Shown += (_, _) =>
            {
                form.Refresh();
                form.Text = title;
            };
            System.Windows.Forms.Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    internal static async Task CheckWindowCaptureAsync()
    {
        var title = $"Arcanum capture fixture {Guid.NewGuid():N}";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Arcanum.Checks.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "--media-capture-fixture", title })
            start.ArgumentList.Add(argument);
        using var fixture = Process.Start(start) ?? throw new InvalidOperationException("Could not start the capture fixture.");
        try
        {
            VisionWindowCapture.Candidate? candidate = null;
            await UntilAsync(() =>
            {
                if (fixture.HasExited)
                    throw new InvalidOperationException($"The capture fixture exited with code {fixture.ExitCode}.");
                candidate = VisionWindowCapture.ListWindows(0)
                    .FirstOrDefault(item => item.Title == title && item.ProcessId == fixture.Id);
                return candidate is not null;
            }, () => "The capture picker did not list the external fixture window.");
            var captured = await Task.Run(() => VisionWindowCapture.Capture(candidate!));
            using var png = new MemoryStream(captured);
            var frame = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            var blue = 0;
            for (var index = 0; index < pixels.Length; index += 4)
                if (pixels[index] > 220 && pixels[index + 1] < 40 && pixels[index + 2] < 40)
                    blue++;
            if (blue < bitmap.PixelWidth * bitmap.PixelHeight / 4)
            {
                var samplePath = Path.Combine(Path.GetTempPath(), "Arcanum-capture-fixture-failure.png");
                File.WriteAllBytes(samplePath, captured);
                throw new InvalidOperationException($"The {bitmap.PixelWidth}×{bitmap.PixelHeight} capture had {blue} blue pixels. See {samplePath}.");
            }
        }
        finally
        {
            fixture.CloseMainWindow();
            if (!fixture.WaitForExit(2000))
            {
                fixture.Kill();
                await fixture.WaitForExitAsync();
            }
        }
    }

    private static T Get<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"Missing {name}.");

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static async Task UntilAsync(Func<bool> predicate, Func<string> describe)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(45))
                throw new InvalidOperationException(describe());
            await Task.Delay(40);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
