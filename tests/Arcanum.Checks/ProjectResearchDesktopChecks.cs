using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class ProjectResearchDesktopChecks
{
    internal static Task CheckProjectNameLayoutAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App(startDesktop: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.InitializeComponent();
                var owner = new Window { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
                owner.Show();
                try
                {
                    const string sample = "Project Agjpqy";
                    foreach (var project in new ChatProject?[] { null, new(Guid.NewGuid(), sample, "", "", "") })
                    {
                        var dialog = new ProjectDialog(owner, project) { ShowActivated = false, Opacity = 0 };
                        dialog.Show();
                        try
                        {
                            var name = Find<TextBox>(dialog, "ProjectNameInput");
                            if (project is null)
                                name.Text = sample;
                            foreach (var size in new[] { 14d, 20d })
                            {
                                name.FontSize = size;
                                dialog.UpdateLayout();
                                var host = (ScrollViewer)name.Template.FindName("PART_ContentHost", name);
                                if (name.Text != sample || host.ExtentHeight <= 0 || host.ViewportHeight < host.ExtentHeight)
                                    throw new InvalidOperationException(
                                        $"{dialog.Title} clips the project name at font size {size}.");
                            }
                        }
                        finally { dialog.Close(); }
                    }
                }
                finally { owner.Close(); }
                Console.WriteLine("New project and Edit project show the full name at normal and enlarged text sizes.");
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    internal static Task RunAsync(string runtime, string model, string scratch, bool writing = false, bool office = false, bool assets = false)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            Exception? failure = null;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await ExerciseAsync(runtime, model, scratch, writing, office, assets); }
                catch (Exception error) { failure = error; }
                finally { app.Dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
            if (failure is null)
                completion.SetResult();
            else
                completion.SetException(failure);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task ExerciseAsync(string runtime, string model, string scratch, bool writing, bool office, bool assets)
    {
        var directory = Directory.CreateDirectory(Path.Combine(scratch, "pass4-desktop-" + Guid.NewGuid().ToString("N"))).FullName;
        var store = new SqliteConversationStore(Path.Combine(directory, "chats.sqlite3"));
        var library = new ProjectResearchStore(store, directory);
        var project = store.CreateProject(new("Harbor planning"));
        var conversation = store.CreateConversation(project.Id);
        store.SaveDraft(conversation.Id, "An independent draft.");
        var minutes = Path.Combine(directory, "harbor-minutes.txt");
        var survey = Path.Combine(directory, "harbor-survey.txt");
        File.WriteAllText(minutes, "Harbor planning minutes state the expected opening month is April. No inspections were reported.");
        File.WriteAllText(survey, "Harbor engineering survey gives an opening month of June. Pier inspection is required first.");
        var preferences = Path.Combine(directory, "preferences.json");
        File.WriteAllText(preferences, JsonSerializer.Serialize(new
        {
            ModelPath = model, Models = new[] { model }, Backend = (int)ComputeBackend.Cpu, AutoBackend = false
        }));
        var app = new MainWindow(store, runtime, preferences, 0)
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        var composer = Find<TextBox>(app, "Composer");
        _ = ApplicationCommands.Paste.CanExecute(null, composer);
        app.Show();
        try
        {
            await UntilAsync(() => app.ModelStatus.Text.EndsWith("Ready", StringComparison.Ordinal) &&
                Find<Button>(app, "ProjectPickerButton").IsEnabled, "The selected local model did not become ready.");
            if (assets)
            {
                await ExerciseAssetsAsync(app, directory);
                return;
            }
            if (office)
            {
                await ExerciseOfficeAsync(app, store, conversation, directory);
                return;
            }
            if (writing)
            {
                await ExerciseWritingAsync(app, store, library, project, conversation, directory);
                return;
            }
            var open = Find<Button>(app, "ProjectWorkspaceButton");
            Require(open.IsVisible, "Project actions must appear in a project chat.");
            Click(open);
            var workspace = Find<Grid>(app, "WorkspacePages");
            var view = workspace.Children.OfType<ProjectResearchView>().Single();
            var blank = Path.Combine(directory, "blank.txt");
            File.WriteAllText(blank, "   ");
            await view.IndexAsync([blank]);
            Require(Find<Button>(view, "ImportSourcesButton").IsEnabled && library.ListSources(project.Id).Count == 0 &&
                Find<TextBlock>(view, "ProjectStatus").Text.Contains("blank.txt", StringComparison.Ordinal),
                "An invalid source must be reported without disabling further imports.");
            await view.IndexAsync([minutes, survey]);
            Require(Find<ListBox>(view, "SourceItems").Items.Count == 2, "The Project Sources UI must show both imports.");
            Capture(app, directory, "sources");
            Find<TabControl>(view, "ProjectTabs").SelectedIndex = 1;
            Find<TextBox>(view, "QuestionInput").Text = "Compare the harbor opening dates. Cite both sources and state the difference.";
            await view.SearchAsync();
            Require(Find<ListBox>(view, "EvidenceItems").Items.Count == 2, "Project research must show both matching excerpts.");
            Capture(app, directory, "search");
            await view.WriteReportAsync();
            var messages = store.ReadMessages(conversation.Id);
            var reply = messages[^1];
            Require(reply is { Role: ChatRole.Assistant, Status: ReplyStatus.Completed or ReplyStatus.Limited } &&
                reply.Text.Length > 0, "The GGUF did not write a report.");
            Require(library.ListCitations(project.Id, reply.Id).Count == 2, "The reply must persist both supplied source excerpts.");
            Require(library.ListCitations(project.Id, reply.Id).All(citation => citation.Cited) &&
                !reply.Text.Contains("2023", StringComparison.Ordinal), "The report must retain cited evidence and omit the unsupported fixture date.");
            Require(store.ReadDraft(conversation.Id) == "An independent draft." && composer.Text == "An independent draft.",
                "A report must not replace the independent composer draft.");
            var report = library.ListArtifacts(project.Id, reply.Id).Single();
            Require(workspace.Children.OfType<ArtifactEditorView>().Single().IsVisible, "The completed report must open beside the transcript.");
            var originalReport = library.ListRevisions(project.Id, report.Id).Single();
            Require(originalReport.Content.Contains("April", StringComparison.Ordinal) && originalReport.Content.Contains("June", StringComparison.Ordinal),
                "The report must carry both exact supporting excerpts.");
            Capture(app, directory, "report");
            var exported = Path.Combine(directory, "Harbor report.md");
            ArtifactExports.Write(exported, report.Title, originalReport.Content);
            Require(File.ReadAllText(exported) == originalReport.Content, "Exported Markdown did not reproduce the original report.");

            var minutesSource = library.ListSources(project.Id).Single(source => source.Name == "harbor-minutes.txt");
            File.WriteAllText(minutes, "Harbor planning minutes now give August as the expected opening month.");
            await view.IndexAsync([minutes], minutesSource);
            var transcript = Find<ListBox>(app, "Transcript");
            transcript.ScrollIntoView(transcript.Items[^1]);
            app.UpdateLayout();
            var row = (DependencyObject?)transcript.ItemContainerGenerator.ContainerFromIndex(transcript.Items.Count - 1);
            var result = Descendant<Button>(row, button => button.Name == "ResearchResultButton");
            Require(result is { IsVisible: true }, "The producing reply must expose its sources and artifacts.");
            Click(result!);
            app.UpdateLayout();
            var resultTab = workspace.Children.OfType<ScrollViewer>().Single(item =>
                AutomationProperties.GetName(item) == "Cited sources and saved artifacts");
            var oldEdition = Descendant<Button>(resultTab, button => button.Content is TextBlock block &&
                block.Text.Contains("harbor-minutes.txt", StringComparison.Ordinal));
            Require(oldEdition?.Content is TextBlock label && label.Text.Contains("historical", StringComparison.Ordinal),
                "The citation inspector must identify an updated source as historical.");
            Click(oldEdition!);
            app.UpdateLayout();
            var sourceTab = workspace.Children.OfType<ProjectSourceInspector>().Single();
            var passage = Descendant<TextBox>(sourceTab, textbox => AutomationProperties.GetName(textbox) == "Exact extracted excerpt");
            Require(passage?.Text.Contains("April", StringComparison.Ordinal) == true && !passage.Text.Contains("August", StringComparison.Ordinal),
                "The citation must open the exact passage from the cited revision.");
            Capture(app, directory, "citation");
            Console.WriteLine($"WPF wrote, reopened and exported a real-GGUF project report, and opened the original source passage after an update. {directory}");
        }
        finally
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.Closed += (_, _) => closed.SetResult();
            app.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    private static async Task ExerciseAssetsAsync(MainWindow app, string directory)
    {
        var menu = Find<Button>(app, "MediaMenuButton").ContextMenu;
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Assets"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var media = Find<Grid>(app, "WorkspacePages").Children.OfType<TabControl>().Single();
        var assets = (AssetMediaView)((TabItem)media.SelectedItem).Content;
        var status = Find<TextBlock>(assets, "AssetStatus");
        await assets.GenerateAsync(GameAssetKind.Blockout, "Make exactly one blue box centered at [0,0.5,0], sized [1,1,1]. Name it Crate.");
        Require(Find<StackPanel>(assets, "AssetMeshPanel").IsVisible &&
            Find<Button>(assets, "ExportAsset").Content.Equals("Export GLB…"), status.Text);
        Capture(app, directory, "asset-blockout");
        var sawSamplingPercentage = false;
        var meter = Find<ProgressBar>(assets, "AssetJobProgress");
        meter.ValueChanged += (_, args) => sawSamplingPercentage |= args.NewValue is > 0 and < 100;
        await assets.GenerateAsync(GameAssetKind.Icon, "A green glass vial with a cork stopper, icon for a fantasy game.");
        Require(sawSamplingPercentage, "The real Vulkan worker should report an intermediate sampling percentage.");
        Require(Find<Image>(assets, "AssetImage").Source is BitmapSource bitmap && bitmap.PixelWidth == 1024 &&
            Find<Button>(assets, "ExportAsset").Content.Equals("Export PNG…"), status.Text);
        Capture(app, directory, "asset-image");
        Console.WriteLine($"WPF generated a model-driven 3D preview and a real Vulkan 2D asset. {directory}");
    }

    private static async Task ExerciseOfficeAsync(MainWindow app, SqliteConversationStore store, Conversation conversation, string directory)
    {
        var menu = Find<Button>(app, "MediaMenuButton").ContextMenu;
        menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Office"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var media = Find<Grid>(app, "WorkspacePages").Children.OfType<TabControl>().Single();
        Require(media.SelectedItem is TabItem { Header: "Office", Content: OfficeMediaView },
            "Office should open in the Media workspace.");
        var office = (OfficeMediaView)((TabItem)media.SelectedItem).Content;
        var status = Find<TextBlock>(office, "OfficeStatus");
        await office.GenerateDraftAsync("Harbor kickoff",
            "Create one slide titled Harbor kickoff. Write one bullet: Inspect the north pier. Add speaker notes: Ask for the inspection date.");
        Require(status.Text == "Draft ready to export.", status.Text);
        var presentation = Path.Combine(directory, "Harbor kickoff.pptx");
        await office.ExportAsync(presentation);
        Require(File.Exists(presentation), status.Text);
        var notes = await DocumentExtraction.ExtractAsync(presentation, CancellationToken.None);
        Require(notes.Any(passage => passage.Text.Contains("Harbor kickoff", StringComparison.OrdinalIgnoreCase)),
            "The generated PowerPoint deck should contain editable title text.");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(presentation))
            Require(zip.GetEntry("ppt/notesSlides/notesSlide2.xml") is not null, "The deck must include a native notes part.");

        Find<ComboBox>(office, "OfficeFormat").SelectedIndex = 1;
        await office.GenerateDraftAsync("Supplies", "Create a workbook with exactly two columns, Item and Cost, and two rows: Rope 12, Lamp 8. Use numeric cost cells.");
        Require(status.Text == "Draft ready to export.", status.Text);
        var generated = Path.Combine(directory, "Supplies.xlsx");
        await office.ExportAsync(generated);
        Require(File.Exists(generated), status.Text);
        var read = TableAnalysisSource.Open(generated).Read("Data");
        Require(read.Rows.Count >= 1, "A generated workbook must open as a populated table.");

        var csv = Path.Combine(directory, "source costs.csv");
        await File.WriteAllTextAsync(csv, "Item,Cost,ID\nRope,12,0042\nLamp,8,0007\n=2+6,10,0010\n");
        await office.ImportCsvAsync(csv);
        var workbook = Path.Combine(directory, "Harbor costs.xlsx");
        await office.ExportAsync(workbook);
        Require(File.Exists(workbook), status.Text);
        var table = TableAnalysisSource.Open(workbook).Read("Data");
        Require(table.Rows[0].Cells[2].Text == "0042" && table.Rows[2].Cells[0] is { Text: "=2+6", IsFormula: false },
            "Imported identifiers must stay text and imported formulas must stay inert.");
        Require(table.Rows[^1].Cells[1] is { Text: "30", IsFormula: true },
            "The numeric total must be a live formula with the verified value 30.");
        using (var zip = System.IO.Compression.ZipFile.OpenRead(workbook))
            Require(zip.GetEntry("xl/charts/chart1.xml") is not null, "The workbook must contain an editable native chart.");
        Require(store.ReadMessages(conversation.Id).Count == 0 && store.ReadDraft(conversation.Id) == "An independent draft.",
            "Office generation should keep the chat and composer draft intact.");
        Capture(app, directory, "office-workbook");
        Console.WriteLine($"WPF created an editable PowerPoint deck, an AI workbook, and a CSV-backed workbook with a formula and chart. {directory}");
    }

    private static async Task ExerciseWritingAsync(MainWindow app, SqliteConversationStore store,
        ProjectResearchStore library, ChatProject project, Conversation conversation, string directory)
    {
        var menu = Find<Button>(app, "MediaMenuButton").ContextMenu;
        var writingItem = menu.Items.OfType<MenuItem>().SingleOrDefault(item => Equals(item.Header, "Writing"));
        Require(writingItem is not null, "The Media and files menu should expose Writing.");
        writingItem!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, writingItem));
        var workspace = Find<Grid>(app, "WorkspacePages");
        var media = workspace.Children.OfType<TabControl>().Single();
        Require(media.SelectedItem is TabItem { Header: "Writing", Content: FrameworkElement },
            "The Media workspace should open its Writing tab.");
        var writing = (FrameworkElement)((TabItem)media.SelectedItem).Content;
        await UntilAsync(() => Find<ComboBox>(writing, "WritingProject").SelectedItem is ChatProject active && active.Id == project.Id,
            "Writing should start in the current chat's project.");
        await library.ImportSourceAsync(project.Id, Path.Combine(directory, "harbor-minutes.txt"), CancellationToken.None);
        Find<TextBox>(writing, "WritingTitle").Text = "Harbor story";
        Find<TextBox>(writing, "WritingBrief").Text = "Write two short sentences about a lighthouse keeper greeting a ship.";
        Find<TextBox>(writing, "WritingSources").Text = "harbor";
        Capture(app, directory, "writing");
        Click(Find<Button>(writing, "RunWriting"));
        await UntilAsync(() => library.ListArtifacts(project.Id).Count == 1 ||
            Find<Button>(writing, "RunWriting").IsEnabled, "Writing did not finish generating a project document.");
        Require(library.ListArtifacts(project.Id).Count == 1, Find<TextBlock>(writing, "WritingStatus").Text);
        var artifact = library.ListArtifacts(project.Id).Single();
        var first = library.ListRevisions(project.Id, artifact.Id).Single();
        await UntilAsync(() => workspace.Children.OfType<ArtifactEditorView>().SingleOrDefault()?.IsVisible == true,
            "Writing should open its result in the existing document editor.");
        Require(first.Content.Contains("harbor-minutes.txt · revision 1", StringComparison.Ordinal),
            "Writing should identify the exact source revision it used.");
        writingItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, writingItem));
        Find<ComboBox>(writing, "WritingTask").SelectedIndex = 2;
        Find<ComboBox>(writing, "WritingDocument").SelectedItem =
            Find<ComboBox>(writing, "WritingDocument").Items.OfType<ProjectArtifact>().Single();
        Find<TextBox>(writing, "WritingBrief").Text = "Rewrite this in a single sentence and mention a blue ship.";
        Click(Find<Button>(writing, "RunWriting"));
        await UntilAsync(() => library.ListRevisions(project.Id, artifact.Id).Count == 2 ||
            Find<Button>(writing, "RunWriting").IsEnabled, "Writing did not finish generating the revision.");
        Require(library.ListRevisions(project.Id, artifact.Id).Count == 2, Find<TextBlock>(writing, "WritingStatus").Text);
        var latest = library.ListRevisions(project.Id, artifact.Id)[0];
        Require(latest.Content.Length > 0 && library.ListArtifacts(project.Id).Count == 1 &&
            store.ReadMessages(conversation.Id).Count == 0 && store.ReadDraft(conversation.Id) == "An independent draft.",
            "Revision generation should update the document and preserve the existing chat and draft.");
        var path = Path.Combine(directory, "Harbor story.docx");
        ArtifactExports.Write(path, artifact.Title, latest.Content);
        Require((await DocumentExtraction.ExtractAsync(path, CancellationToken.None)).Count > 0, "The generated revision should export as a readable Word document.");
        Console.WriteLine($"WPF Writing created a local draft, revised it in place, and exported it as Word. {directory}");
    }

    private static void Capture(MainWindow window, string directory, string name)
    {
        if (Environment.GetEnvironmentVariable("ARCANUM_CAPTURE_LAYOUT") != "1")
            return;
        var layout = Find<FrameworkElement>(window, "WindowLayout");
        layout.UpdateLayout();
        var width = (int)Math.Ceiling(layout.ActualWidth);
        var height = (int)Math.Ceiling(layout.ActualHeight);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(layout);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(directory, name + ".png"));
        encoder.Save(output);
    }

    private static T Find<T>(FrameworkElement root, string name) where T : class =>
        root.FindName(name) as T ?? throw new InvalidOperationException("Missing UI control " + name);

    private static T? Descendant<T>(DependencyObject? root, Predicate<T> matches) where T : DependencyObject
    {
        if (root is null)
            return null;
        if (root is T item && matches(item))
            return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Descendant(VisualTreeHelper.GetChild(root, i), matches) is { } child)
                return child;
        return null;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static async Task UntilAsync(Func<bool> condition, string message)
    {
        var end = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!condition() && DateTimeOffset.UtcNow < end)
            await Task.Delay(25);
        Require(condition(), message);
    }

    private static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }
}
