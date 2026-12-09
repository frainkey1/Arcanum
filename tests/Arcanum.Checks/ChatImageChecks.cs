using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class ChatImageChecks
{
    private const string NamedRetry = "Try that again, generate the lighthouse in blue please.";

    internal static void CheckPackFolder(string directory)
    {
        var bundled = Path.Combine(directory, "runtime", "chat-image");
        ChatImagePackView.PrepareModelFolder(bundled, hasOverride: false);
        if (!Directory.Exists(bundled))
            throw new InvalidOperationException("Opening the bundled image pack location should create it on demand.");

        var custom = Path.Combine(directory, "custom-image-pack");
        try
        {
            ChatImagePackView.PrepareModelFolder(custom, hasOverride: true);
            throw new InvalidOperationException("Opening a missing custom pack should report that it is unavailable.");
        }
        catch (DirectoryNotFoundException error) when (error.Message.Contains("Choose pack folder", StringComparison.Ordinal)) { }
        if (Directory.Exists(custom))
            throw new InvalidOperationException("Opening a missing custom pack should leave its location alone.");

        Directory.CreateDirectory(custom);
        ChatImagePackView.PrepareModelFolder(custom, hasOverride: true);
        Console.WriteLine("Chat image pack folder checks passed for a clean install and custom locations.");
    }

    internal static void CheckRouting()
    {
        foreach (var request in new[]
        {
            "Make me an image of a lighthouse in a storm.",
            "Could you please generate an oil painting of a blue hill?",
            "Draw a cat by the window.",
            "Generate a 3D render of a robot.",
            "/image a red lighthouse"
        })
        {
            if (ChatImagePrompt.Read(request) is not { Length: > 0 })
                throw new InvalidOperationException($"Image request was not recognized: {request}");
        }
        foreach (var request in new[]
        {
            "How can I create an image?",
            "Draw a conclusion from these results.",
            "Draw up a contract.",
            "Paint a picture in words.",
            "Make a picture frame out of cardboard.",
            "Make an image generation pipeline.",
            "Generate an image caption for the attached photo.",
            "Create a photo album layout.",
            "Show me the picture I attached.",
            "Give me a prompt for an image of a lighthouse.",
            "Write a short poem about a cat."
        })
        {
            if (ChatImagePrompt.Read(request) is not null)
                throw new InvalidOperationException($"Text request was routed to images: {request}");
        }
        var variation = ChatImagePrompt.ReadVariation("can you generate one more but in blue?");
        if (variation != "in blue" || ChatImagePrompt.ReadVariation("Can you generate one more example?") is not null ||
            !ChatImagePrompt.ApplyVariation("an image of a red lighthouse in a storm", variation).Contains("a blue lighthouse", StringComparison.Ordinal))
            throw new InvalidOperationException("An image follow-up should retain the subject, apply the new color, and leave text requests alone.");
        if (ChatImagePrompt.ReadNamedColorVariation(NamedRetry) is not ("lighthouse", "in blue") ||
            !ChatImagePrompt.DescribesSubject("an image of a red lighthouse in a storm", "lighthouse") ||
            ChatImagePrompt.DescribesSubject("a blue lighthouse", "house"))
            throw new InvalidOperationException("Named image retries should identify the requested subject and match it as a whole word.");
        Console.WriteLine("Chat image routing distinguishes direct requests, contextual variations, and named retries from text prompts.");
    }

    internal static Task RunDesktopAsync(string runtime, string textModel, string scratch)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false);
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Exception? failure = null;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await ExerciseAsync(runtime, textModel, scratch); }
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
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(5));
    }

    private static async Task ExerciseAsync(string runtime, string textModel, string scratch)
    {
        var directory = Path.Combine(scratch, $"chat-image-desktop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "chat.sqlite3");
        var preferences = Path.Combine(directory, "preferences.json");
        var originalMediaConfig = Path.Combine(directory, "media-generation.json");
        const string originalMedia = "{\"ImageCheckpoint\":\"Separate SD profile\"}";
        File.WriteAllText(originalMediaConfig, originalMedia);
        var store = new SqliteConversationStore(database);
        var window = new MainWindow(store, runtime, preferences, 0);
        Guid chatId;
        Guid imageReplyId;
        try
        {
            window.Show();
            var composer = Get<TextBox>(window, "Composer");
            composer.Text = "Make me an image of a red lighthouse surrounded by stormy seas.";
            if (!window.CanSend)
                throw new InvalidOperationException("Normal Send should accept image requests without a text model loaded.");
            PressEnter(composer);

            await UntilAsync(() => store.ListConversations().Count == 1,
                () => Get<TextBlock>(window, "ChatStatus").Text);
            chatId = store.ListConversations().Single().Id;
            composer.Text = "/stop";
            PressEnter(composer);
            await UntilAsync(() => store.ReadMessages(chatId).Last().Status == ReplyStatus.Stopped,
                () => "Stopping an image turn should preserve its original prompt and stopped reply.");
            var retry = Get<Button>(window, "RetryButton");
            await UntilAsync(() => retry.IsEnabled, () => Get<TextBlock>(window, "ErrorText").Text);
            composer.Text = "Preserve this draft while retrying.";
            Click(retry);

            var transcript = Get<ListBox>(window, "Transcript");
            await UntilAsync(() => transcript.Items.OfType<TranscriptItem>().Any(item => item.IsChatImage && item.InlineImage is not null),
                () => Get<TextBlock>(window, "ErrorText").Text + " " + Get<TextBlock>(window, "ChatStatus").Text);
            imageReplyId = store.ReadMessages(chatId).Last().Id;
            if (composer.Text != "Preserve this draft while retrying." || File.ReadAllText(originalMediaConfig) != originalMedia)
                throw new InvalidOperationException("The image reply must preserve the draft and the standalone generation settings.");
        }
        finally { await CloseAsync(window); }

        File.WriteAllText(preferences, JsonSerializer.Serialize(new { ModelPath = textModel, AutoBackend = true }));
        var reopened = new MainWindow(store, runtime, preferences, 0);
        try
        {
            reopened.Show();
            var transcript = Get<ListBox>(reopened, "Transcript");
            var reopenedItem = transcript.Items.OfType<TranscriptItem>().Single(item => item.Id == imageReplyId);
            if (reopenedItem.InlineImage is null)
                throw new InvalidOperationException("An inline image must reopen from the saved chat reply.");
            var composer = Get<TextBox>(reopened, "Composer");
            await UntilAsync(() => reopened.ModelStatus.Text.EndsWith("Ready", StringComparison.Ordinal),
                () => Get<TextBlock>(reopened, "RuntimeStatus").Text);
            composer.Text = "Say hello in one word.";
            PressEnter(composer);
            await UntilAsync(() => store.ReadMessages(chatId).Last() is { Status: ReplyStatus.Completed } latest &&
                latest.Id != imageReplyId && latest.Model != MainWindow.ChatImageModelName,

                () => "Ordinary text should still work on the same conversation after image generation.");
            await UntilAsync(() => Get<ListBox>(reopened, "History").IsEnabled, () => "The text turn did not release the chat.");
            var oldTurn = store.BeginTurn(chatId, "can you generate one more but in blue?", Path.GetFileName(textModel));
            store.SaveReply(oldTurn with { Status = ReplyStatus.Completed, Text = "Here is the image with a blue theme." });
            composer.Text = NamedRetry;
            PressEnter(composer);
            await UntilAsync(() => transcript.Items.OfType<TranscriptItem>().LastOrDefault() is { IsChatImage: true, InlineImage: not null } image &&
                image.Id != imageReplyId, () => Get<TextBlock>(reopened, "ErrorText").Text + " " + Get<TextBlock>(reopened, "ChatStatus").Text);
            await UntilAsync(() => Get<ListBox>(reopened, "History").IsEnabled, () => "The image turn did not release the chat.");
            if (!reopened.ModelStatus.Text.EndsWith(" · Ready", StringComparison.Ordinal))
                throw new InvalidOperationException("The chat model should reload after an image without another prompt.");

            var lighthouseReplyId = store.ReadMessages(chatId).Last().Id;
            composer.Text = "can you generate an image of a box of crayons";
            PressEnter(composer);
            await UntilAsync(() => transcript.Items.OfType<TranscriptItem>().LastOrDefault() is { IsChatImage: true, InlineImage: not null } image &&
                image.Id != lighthouseReplyId, () => Get<TextBlock>(reopened, "ErrorText").Text + " " + Get<TextBlock>(reopened, "ChatStatus").Text);
            await UntilAsync(() => Get<ListBox>(reopened, "History").IsEnabled, () => "The crayon image turn did not release the chat.");
            if (!reopened.ModelStatus.Text.EndsWith(" · Ready", StringComparison.Ordinal))
                throw new InvalidOperationException("The chat model did not return to Ready after the crayon image.");

            var crayonReplyId = store.ReadMessages(chatId).Last().Id;
            composer.Text = "thank you";
            PressEnter(composer);
            await UntilAsync(() => store.ReadMessages(chatId).Last() is { Status: ReplyStatus.Completed } latest &&
                latest.Id != crayonReplyId && latest.Model != MainWindow.ChatImageModelName,
                () => Get<TextBlock>(reopened, "ErrorText").Text + " " + Get<TextBlock>(reopened, "ChatStatus").Text);
            await UntilAsync(() => Get<ListBox>(reopened, "History").IsEnabled, () => "The thank-you turn did not release the chat.");
            var original = store.ReadMessages(chatId);
            var acknowledgment = original[^1].Text;
            if (original[^2] is not { Role: ChatRole.User, Text: "thank you" } ||
                !new[] { "welcome", "glad", "pleasure", "anytime", "thank", "happy", "no problem" }
                    .Any(word => acknowledgment.Contains(word, StringComparison.OrdinalIgnoreCase)) ||
                acknowledgment.StartsWith("Here is", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Expected the model to acknowledge the follow-up. Actual reply: {acknowledgment}");
            Console.WriteLine($"After the crayon image, {Path.GetFileName(textModel)} replied to thank you: {acknowledgment}");
            var prefix = store.ReadMessages(chatId, imageReplyId)
                .Select(message => (message.Role, message.Text, message.Status, message.Model));
            reopenedItem = transcript.Items.OfType<TranscriptItem>().Single(item => item.Id == imageReplyId);
            transcript.ScrollIntoView(reopenedItem);
            reopened.UpdateLayout();
            var row = transcript.ItemContainerGenerator.ContainerFromItem(reopenedItem);
            var fork = DesktopChecks.Descendant<Button>(row, "ForkReplyButton");
            var copy = DesktopChecks.Descendant<Button>(row, "CopyReplyButton");
            if (fork is not { IsEnabled: true, ToolTip: "Branch in new chat" } || copy is not { ToolTip: "Copy" })
                throw new InvalidOperationException("Image replies should expose compact Branch and Copy controls.");
            Click(fork);
            var branch = store.ListConversations().Single(chat => chat.Id != chatId);
            var copied = store.ReadMessages(branch.Id);
            if (!copied.Select(message => (message.Role, message.Text, message.Status, message.Model)).SequenceEqual(prefix) ||
                copied[^1].Id == imageReplyId ||
                copied[^1].Model != MainWindow.ChatImageModelName || store.ReadMessages(chatId).Count != original.Count ||
                transcript.Items.OfType<TranscriptItem>().LastOrDefault()?.InlineImage is null)
                throw new InvalidOperationException("The new chat should contain the prefix and its image, and leave the original chat intact.");
        }
        finally { await CloseAsync(reopened); }
        Console.WriteLine("Enter submission, image retries, the blue lighthouse follow-up, saved image reopening, and branching with a copied image passed.");
    }

    private static async Task CloseAsync(Window window)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Close();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static T Get<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"Missing {name}.");

    private static void PressEnter(TextBox composer) =>
        composer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(composer),
            Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static async Task UntilAsync(Func<bool> predicate, Func<string> describe)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate())
        {
            if (clock.Elapsed > TimeSpan.FromMinutes(2))
                throw new InvalidOperationException(describe());
            await Task.Delay(50);
        }
    }
}
