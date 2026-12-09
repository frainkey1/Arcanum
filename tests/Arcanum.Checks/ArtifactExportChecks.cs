using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class ArtifactExportChecks
{
    private const string Title = "Field notes – café & <review>";
    private const string Content = "# Unicode 🛤️\r\n\r\nColumn\tvalue\r\n<script>ignored()</script> & <img src='https://example.invalid/a'>";

    public static void Run(string directory)
    {
        foreach (var extension in new[] { ".txt", ".md" })
        {
            var path = Path.Combine(directory, "révision" + extension);
            ArtifactExports.Write(path, Title, Content);
            Require(File.ReadAllBytes(path).SequenceEqual(Encoding.UTF8.GetBytes(Content)),
                $"{extension} must retain the exact revision content in UTF-8.");
        }

        var htmlPath = Path.Combine(directory, "révision.html");
        ArtifactExports.Write(htmlPath, Title, Content);
        var html = XDocument.Load(htmlPath, LoadOptions.PreserveWhitespace);
        Require(html.Root?.Element("head")?.Element("title")?.Value == Title, "HTML must preserve the escaped title.");
        Require(html.Root?.Element("body")?.Element("pre")?.Value == Content.ReplaceLineEndings("\n"),
            "HTML must carry all revision content as selectable display text.");
        Require(!html.Descendants("script").Any() && !html.Descendants("img").Any(),
            "HTML source text must never create active content or remote resource elements.");

        var docxPath = Path.Combine(directory, "révision.docx");
        ArtifactExports.Write(docxPath, Title, Content);
        using (var archive = ZipFile.OpenRead(docxPath))
        {
            var types = ReadPart(archive, "[Content_Types].xml");
            Require(types.Root?.Elements().Any(entry => (string?)entry.Attribute("PartName") == "/word/document.xml" &&
                (string?)entry.Attribute("ContentType") == "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml") == true,
                "The DOCX package must declare a native Word main document part.");
            var relationships = ReadPart(archive, "_rels/.rels");
            Require(relationships.Root?.Elements().Any(entry => (string?)entry.Attribute("Target") == "word/document.xml" &&
                ((string?)entry.Attribute("Type"))?.EndsWith("/officeDocument", StringComparison.Ordinal) == true) == true,
                "The DOCX package must locate its Word document through the root relationship.");
            XNamespace word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            var document = ReadPart(archive, "word/document.xml");
            var paragraphs = document.Descendants(word + "p").Select(paragraph => string.Concat(
                paragraph.Descendants().Where(element => element.Name == word + "t" || element.Name == word + "tab")
                    .Select(element => element.Name == word + "tab" ? "\t" : element.Value))).ToArray();
            Require(paragraphs.SequenceEqual(new[] { Title, "# Unicode 🛤️", "", "Column\tvalue",
                "<script>ignored()</script> & <img src='https://example.invalid/a'>" }),
                "The native DOCX must preserve title, Unicode, paragraphs, tabs, and literal markup.");
        }

        var existing = Path.Combine(directory, "existing.bin");
        File.WriteAllText(existing, "Keep this file.");
        try
        {
            ArtifactExports.Write(existing, Title, Content);
            throw new InvalidOperationException("Unsupported artifact export formats must fail.");
        }
        catch (NotSupportedException)
        {
            Require(File.ReadAllText(existing) == "Keep this file.", "A failed export must preserve an existing destination.");
        }

        Console.WriteLine("Artifact text, Markdown, script-free HTML, native Word and failed export preservation passed.");
    }

    public static Task RunDesktopAsync(string scratch)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false);
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await ExerciseDesktopAsync(scratch); result.TrySetResult(); }
                catch (Exception error) { result.TrySetException(error); }
                finally { app.Dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.WaitAsync(TimeSpan.FromMinutes(2));
    }

    private static async Task ExerciseDesktopAsync(string scratch)
    {
        var directory = Path.Combine(scratch, $"artifact-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        Run(directory);
        var chats = new SqliteConversationStore(Path.Combine(directory, "chats.sqlite3"));
        var project = chats.CreateProject(new("Artifact fixture", "", "", ""));
        var store = new ProjectResearchStore(chats, directory);
        var artifact = store.CreateArtifact(project.Id, Title, "Note", Content);
        const string next = "Revised field report.\nSecond line with café and 日本語.";
        store.SaveArtifactRevision(project.Id, artifact.Id, next, 1);

        using var editor = new ArtifactEditorView(store, artifact, revision: 1, previewDataFolder: Path.Combine(directory, "Preview"));
        var window = new Window
        {
            Width = 520,
            Height = 620,
            Left = -20000,
            Top = -20000,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Content = editor
        };
        window.Show();
        try
        {
            var choice = Control<ComboBox>(editor, "RevisionPicker");
            var document = Control<TextBox>(editor, "DocumentText");
            var comparison = Control<Button>(editor, "CompareButton");
            var restore = Control<Button>(editor, "RestoreButton");
            var save = Control<Button>(editor, "SaveButton");
            Require(document.IsReadOnly && document.Text == Content, "Opening an exact historical revision must display its read-only content.");
            Click(comparison);
            Require(Control<TextBox>(editor, "OlderText").Text == Content &&
                Control<TextBox>(editor, "CurrentText").Text.ReplaceLineEndings("\n") == next,
                "Comparing must show the exact historical and current saved contents.");
            Capture(editor, Path.Combine(directory, "comparison.png"));

            choice.SelectedIndex = 0;
            document.Text = "Uncommitted draft from the current revision.";
            choice.SelectedIndex = 1;
            Require(editor.HasUnsavedChanges && document.Text == Content, "Reading history must preserve a current draft separately.");
            choice.SelectedIndex = 0;
            Require(document.Text == "Uncommitted draft from the current revision." && save.IsEnabled,
                "Returning to the current revision must restore its unsaved draft.");
            Click(save);
            Require(!editor.HasUnsavedChanges && store.ListRevisions(project.Id, artifact.Id).First().Number == 3,
                "Save must append a durable revision and reset the editor's dirty state.");
            choice.SelectedIndex = 2;
            Click(restore);
            Require(store.ListRevisions(project.Id, artifact.Id).First().Number == 4 && document.Text == Content && !document.IsReadOnly,
                "Restore must append the older text as a fresh current revision.");

            window.Width = 336;
            Capture(editor, Path.Combine(directory, "editor-compact.png"));
            store.SaveArtifactRevision(project.Id, artifact.Id, "Saved by another editor.", 4);
            document.Text = "A draft that must survive a stale save.";
            Click(save);
            Require(editor.HasUnsavedChanges && document.Text == "A draft that must survive a stale save." &&
                store.ListRevisions(project.Id, artifact.Id).First().Content == "Saved by another editor.",
                "An optimistic save conflict must preserve both the new stored revision and the unsaved draft.");

            var pdfContent = "Field report line one.\n" + string.Join('\n', Enumerable.Range(2, 90).Select(line => $"Line {line} includes café."));
            await editor.ExportPdfAsync(Path.Combine(directory, "révision.pdf"), pdfContent);
            var bytes = File.ReadAllBytes(Path.Combine(directory, "révision.pdf"));
            Require(bytes.AsSpan().StartsWith("%PDF-"u8) && Encoding.Latin1.GetString(bytes).TrimEnd().EndsWith("%%EOF", StringComparison.Ordinal),
                "The desktop preview must produce a complete PDF file.");
            Console.WriteLine($"Artifact editor revision and PDF checks passed. Open the PDF and DOCX independently in {directory}");
        }
        finally
        {
            editor.Dispose();
            window.Close();
        }
    }

    private static T Control<T>(ArtifactEditorView editor, string name) where T : FrameworkElement =>
        editor.FindName(name) as T ?? throw new InvalidOperationException($"Missing artifact control {name}.");

    private static void Click(Button button)
    {
        Require(button.IsEnabled, $"The {button.Name} control must be available.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Capture(FrameworkElement view, string path)
    {
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    private static XDocument ReadPart(ZipArchive archive, string path)
    {
        using var stream = (archive.GetEntry(path) ?? throw new InvalidOperationException($"Missing DOCX part {path}.")).Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
