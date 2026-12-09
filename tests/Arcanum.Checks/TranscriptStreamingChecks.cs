using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class TranscriptStreamingChecks
{
    public static Task RunAsync(string runtime, string scratch)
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
                    CheckText();
                    await CheckScrollAsync(runtime, scratch);
                    completion.TrySetResult();
                }
                catch (Exception error) { completion.TrySetException(error); }
                finally { app.Dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static void CheckText()
    {
        var reply = new ReplyText { ContentText = "Hello 😊 there" };
        var originalWord = ((Paragraph)reply.Document.Blocks.FirstBlock).Inlines.FirstInline;
        reply.Selection.Select(originalWord!.ContentStart, originalWord.ContentEnd.GetPositionAtOffset(-1)!);
        var selected = reply.SelectedPlainText();
        var document = reply.Document;
        reply.ContentText += " friend";
        Require(ReferenceEquals(document, reply.Document) && reply.SelectedPlainText() == selected && selected.Length > 0,
            "A normal append should keep the document and existing selection.");
        reply.ContentText += " 😮";
        reply.ContentText += "\u200d💨";
        Require(((Paragraph)reply.Document.Blocks.FirstBlock).Inlines.OfType<InlineUIContainer>()
            .Any(inline => inline.Child is Image { Tag: "😮‍💨" }), "A streamed emoji join should update the complete grapheme.");
        reply.Selection.Select(reply.Document.ContentStart, reply.Document.ContentEnd);
        Require(reply.SelectedPlainText() == reply.ContentText, "Copy should preserve text and joined emoji after streaming.");
        reply.ContentText = "Recycled row";
        reply.Selection.Select(reply.Document.ContentStart, reply.Document.ContentEnd);
        Require(reply.SelectedPlainText() == "Recycled row", "Reused rows should clear their old content.");

        const int batches = 140;
        var prefix = new string('a', 9000);
        var suffix = " A short streamed sentence.";
        // Alternate the first character to force the same full render used for replacement text.
        var appends = Enumerable.Range(1, batches).Select(i => prefix + string.Concat(Enumerable.Repeat(suffix, i))).ToArray();
        var replacements = appends.Select((value, i) => (i % 2 == 0 ? "b" : "c") + value[1..]).ToArray();
        var first = Measure(replacements, prefix);
        var second = Measure(appends, prefix);
        Console.WriteLine($"Rich reply updates ({batches} batches): {first:F1} ms full renders, {second:F1} ms appends.");

        static double Measure(string[] updates, string initial)
        {
            var target = new ReplyText { ContentText = initial };
            var clock = Stopwatch.StartNew();
            foreach (var next in updates)
                target.ContentText = next;
            return clock.Elapsed.TotalMilliseconds;
        }
    }

    private static async Task CheckScrollAsync(string runtime, string scratch)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, Guid.NewGuid().ToString("N"))).FullName;
        using var store = new SqliteConversationStore(Path.Combine(root, "chats.sqlite3"));
        var chat = store.CreateConversation();
        for (var i = 0; i < 75; i++)
        {
            var prior = store.BeginTurn(chat.Id, $"Synthetic turn {i}", "fixture");
            store.SaveReply(prior with { Status = ReplyStatus.Completed, Text = "A saved line.\nAnother saved line." });
        }

        var pending = store.BeginTurn(chat.Id, "A long streaming reply", "fixture");
        var prefs = Path.Combine(root, "preferences.json");
        File.WriteAllText(prefs, JsonSerializer.Serialize(new { Desktop = new { StartNewChat = false } }));
        var window = new MainWindow(store, runtime, prefs, 0) { ShowActivated = false, ShowInTaskbar = false };
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show();
        try
        {
            var list = (ListBox)window.FindName("Transcript");
            var composer = (TextBox)window.FindName("Composer");
            var render = (Action<ChatMessage>)typeof(MainWindow)
                .GetMethod("RenderReply", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate(typeof(Action<ChatMessage>), window);
            window.UpdateLayout();
            var scroll = (ScrollViewer)((Decorator)VisualTreeHelper.GetChild(list, 0)).Child;
            scroll.ScrollToEnd();
            await UntilAsync(() => scroll.ScrollableHeight > 0 && AtBottom(), "Start the test at the transcript end.");

            var text = string.Concat(Enumerable.Repeat("A long reply gains another line.\n", 80));
            var originalExtent = scroll.ExtentHeight;
            render(pending with { Text = text });
            await UntilAsync(() => AtBottom() && scroll.ExtentHeight > originalExtent,
                "A growing reply taller than the viewport should stay pinned to the end.");

            scroll.ScrollToVerticalOffset(scroll.ScrollableHeight / 3);
            await UntilAsync(() => scroll.VerticalOffset > 0 && !AtBottom(), "Scroll back to read earlier turns.");
            var readingOffset = scroll.VerticalOffset;
            composer.AppendText("A draft stays editable while a reply streams.");
            text += string.Concat(Enumerable.Repeat("Additional text while reading.\n", 60));
            render(pending with { Text = text });
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
            Require(Math.Abs(scroll.VerticalOffset - readingOffset) < 2 && composer.Text.Contains("draft", StringComparison.Ordinal),
                "A streamed update should preserve the reading position and composer draft.");

            scroll.ScrollToEnd();
            await UntilAsync(AtBottom, "Returning to the bottom should re-enable following.");
            var previousExtent = scroll.ExtentHeight;
            render(pending with { Text = text + string.Concat(Enumerable.Repeat("More text after following again.\n", 60)) });
            await UntilAsync(() => scroll.ExtentHeight > previousExtent && AtBottom(),
                "The transcript should follow again after the reader returns to the bottom.");
            Console.WriteLine("Long transcript follows new text and preserves the scroll position and draft while reading.");
            bool AtBottom() => scroll.ScrollableHeight - scroll.VerticalOffset < 1;
        }
        finally
        {
            store.SaveReply(pending with { Status = ReplyStatus.Interrupted });
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(25);
        Require(condition(), message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

