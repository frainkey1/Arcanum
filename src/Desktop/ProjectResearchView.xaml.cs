using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public sealed partial class ProjectResearchView : UserControl, IDisposable
{
    private readonly ProjectResearchStore store;
    private readonly ChatProject project;
    private readonly Action<ProjectSource> openSource;
    private readonly Action<ResearchEvidence> openEvidence;
    private readonly Action<ProjectSource> analyze;
    private readonly Action<ProjectArtifact> openArtifact;
    private readonly Action<ProjectArtifact, ArtifactRevision> useRevision;
    private readonly Func<string, IReadOnlyList<ResearchEvidence>, Task<string>> runReport;
    private CancellationTokenSource? work;
    private bool writingReport;
    private bool disposed;
    private bool loaded;

    internal ProjectResearchView(ProjectResearchStore store, ChatProject project, Action<ProjectSource> openSource,
        Action<ResearchEvidence> openEvidence, Action<ProjectSource> analyze, Action<ProjectArtifact> openArtifact,
        Action<ProjectArtifact, ArtifactRevision> useRevision, Func<string, IReadOnlyList<ResearchEvidence>, Task<string>> runReport)
    {
        this.store = store;
        this.project = project;
        this.openSource = openSource;
        this.openEvidence = openEvidence;
        this.analyze = analyze;
        this.openArtifact = openArtifact;
        this.useRevision = useRevision;
        this.runReport = runReport;
        InitializeComponent();
        ProjectName.Text = project.Name;
        loaded = true;
        Refresh();
    }

    internal Guid ProjectId => project.Id;
    internal Task JobCompletion { get; private set; } = Task.CompletedTask;

    internal void Refresh()
    {
        if (disposed)
            return;
        Run(() =>
        {
            var oldStates = (ScopeItems.ItemsSource as IEnumerable<SourceRow> ?? []).ToDictionary(row => row.Source.Id, row => row.Included);
            var oldSource = (SourceItems.SelectedItem as SourceRow)?.Source.Id;
            var sources = store.ListSources(project.Id)
                .Select(source => new SourceRow(source) { Included = oldStates.GetValueOrDefault(source.Id, true) }).ToArray();
            SourceItems.ItemsSource = sources;
            ScopeItems.ItemsSource = sources;
            SourceItems.SelectedItem = sources.FirstOrDefault(source => source.Source.Id == oldSource);
            NoSources.Visibility = sources.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ArtifactItems.ItemsSource = store.ListArtifacts(project.Id);
            ClearEvidence();
            RefreshButtons();
        });
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (work is not null || writingReport || disposed)
            return;
        var dialog = SourceDialog(multiple: true);
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await (JobCompletion = IndexAsync(dialog.FileNames));
    }

    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (work is not null || writingReport || disposed || SourceItems.SelectedItem is not SourceRow row)
            return;
        var dialog = SourceDialog(multiple: false);
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await (JobCompletion = IndexAsync([dialog.FileName], row.Source));
    }

    private static OpenFileDialog SourceDialog(bool multiple) => new()
    {
        Title = multiple ? "Choose project sources" : "Choose the next revision",
        Filter = "Supported documents and images|*.txt;*.md;*.markdown;*.html;*.htm;*.pdf;*.docx;*.xlsx;*.pptx;*.csv;*.json;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|All files|*.*",
        Multiselect = multiple,
        CheckFileExists = true
    };

    internal async Task IndexAsync(IReadOnlyList<string> paths, ProjectSource? replace = null)
    {
        if (disposed || work is not null)
            return;
        using var tokenSource = new CancellationTokenSource();
        work = tokenSource;
        RefreshButtons();
        var imported = 0;
        var errors = new List<string>();
        var cancelled = false;
        try
        {
            foreach (var path in paths)
            {
                if (tokenSource.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                ProjectStatus.Text = $"Indexing {Path.GetFileName(path)}…";
                try
                {
                    await Task.Run(() => store.ImportSourceAsync(project.Id, path, tokenSource.Token, replace), tokenSource.Token);
                    imported++;
                }
                catch (OperationCanceledException) when (tokenSource.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception error) when (IsProjectError(error))
                {
                    if (errors.Count < 5)
                        errors.Add($"{Path.GetFileName(path)} · {error.Message}");
                }
            }
        }
        finally
        {
            work = null;
            if (!disposed)
                RefreshButtons();
        }
        if (disposed)
            return;
        Refresh();
        var result = cancelled ? "Indexing cancelled." : paths.Count == 1 && imported == 1
            ? "Source is ready." : $"{imported} of {paths.Count} sources ready.";
        ProjectStatus.Text = errors.Count == 0 ? result : result + "\n" + string.Join("\n", errors);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => work?.Cancel();

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (SourceItems.SelectedItem is not SourceRow row || work is not null || writingReport)
            return;
        if (MessagePrompt.Show(Window.GetWindow(this), $"Remove {row.Name} from this project’s search? Existing citations keep their source revision.",
            "Remove project source", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        Run(() =>
        {
            store.RemoveSource(project.Id, row.Source);
            Refresh();
            ProjectStatus.Text = "Source removed from search.";
        });
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourceItems.SelectedItem is SourceRow row)
            Run(() => openSource(row.Source));
    }

    private void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (SourceItems.SelectedItem is SourceRow { Source.Extension: ".csv" or ".xlsx" } row)
            Run(() => analyze(row.Source));
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await (JobCompletion = SearchAsync());

    internal async Task SearchAsync()
    {
        if (disposed || writingReport || work is not null)
            return;
        var query = (string.IsNullOrWhiteSpace(SearchTerms.Text) ? QuestionInput.Text : SearchTerms.Text).Trim();
        var chosen = ScopeItems.Items.OfType<SourceRow>().Where(row => row.Included).Select(row => row.Source.Id).ToArray();
        if (query.Length == 0 || chosen.Length == 0)
        {
            ProjectStatus.Text = "Enter a question or search terms and include a source.";
            return;
        }
        using var source = new CancellationTokenSource();
        work = source;
        RefreshButtons();
        ClearEvidence();
        ProjectStatus.Text = "Searching project sources…";
        try
        {
            var matches = await Task.Run(() => store.SearchSources(project.Id, query, chosen, limit: 40), source.Token);
            if (disposed || source.IsCancellationRequested || query != SearchQuery() ||
                !chosen.SequenceEqual(ScopeItems.Items.OfType<SourceRow>().Where(row => row.Included).Select(row => row.Source.Id)))
                return;
            EvidenceItems.ItemsSource = matches.Select(match => new SearchRow(match)).ToArray();
            ProjectStatus.Text = matches.Count == 0 ? "No passages matched. Try a specific name or term from a document."
                : $"{matches.Count} matching passages. Select specific excerpts or use the best matches.";
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (!disposed)
                ProjectStatus.Text = "Search cancelled.";
        }
        catch (Exception error) when (IsProjectError(error))
        {
            if (!disposed)
                ProjectStatus.Text = error.Message;
        }
        finally
        {
            work = null;
            if (!disposed)
                RefreshButtons();
        }
    }

    private string SearchQuery() => (string.IsNullOrWhiteSpace(SearchTerms.Text) ? QuestionInput.Text : SearchTerms.Text).Trim();

    private async void WriteReport_Click(object sender, RoutedEventArgs e) => await (JobCompletion = WriteReportAsync());

    internal async Task WriteReportAsync()
    {
        if (disposed || writingReport || work is not null || string.IsNullOrWhiteSpace(QuestionInput.Text))
            return;
        var question = QuestionInput.Text.Trim();
        if (EvidenceItems.Items.Count == 0)
            await SearchAsync();
        var rows = EvidenceItems.SelectedItems.Count > 0 ? EvidenceItems.SelectedItems.OfType<SearchRow>() : EvidenceItems.Items.OfType<SearchRow>();
        var evidence = ProjectResearchStore.SelectReportEvidence(rows.Select(row => row.Evidence));
        if (disposed || evidence.Count == 0 || question != QuestionInput.Text.Trim())
            return;
        writingReport = true;
        RefreshButtons();
        ProjectStatus.Text = $"Writing from {evidence.Count} project excerpts… Use chat’s Stop control or Esc to interrupt.";
        try
        {
            var result = await runReport(question, evidence);
            if (!disposed)
            {
                ArtifactItems.ItemsSource = store.ListArtifacts(project.Id);
                ProjectStatus.Text = result;
            }
        }
        catch (Exception error) when (IsProjectError(error))
        {
            if (!disposed)
                ProjectStatus.Text = error.Message;
        }
        finally
        {
            writingReport = false;
            if (!disposed)
                RefreshButtons();
        }
    }

    private void Question_Changed(object sender, TextChangedEventArgs e)
    {
        if (loaded)
            ClearEvidence();
    }

    private void Scope_Changed(object sender, RoutedEventArgs e)
    {
        if (loaded)
            ClearEvidence();
    }

    private void OpenEvidence_Click(object sender, RoutedEventArgs e)
    {
        if (EvidenceItems.SelectedItem is SearchRow row)
            Run(() => openEvidence(row.Evidence));
    }

    private void NewNote_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        var name = NoteTitle.Text.Trim();
        if (name.Length == 0)
        {
            ProjectStatus.Text = "Enter a title for the new note.";
            NoteTitle.Focus();
            return;
        }
        var artifact = store.CreateArtifact(project.Id, name, "Note", "");
        NoteTitle.Clear();
        ArtifactItems.ItemsSource = store.ListArtifacts(project.Id);
        ArtifactItems.SelectedItem = artifact;
        openArtifact(artifact);
    });

    private void OpenArtifact_Click(object sender, RoutedEventArgs e)
    {
        if (ArtifactItems.SelectedItem is ProjectArtifact artifact)
            Run(() => openArtifact(artifact));
    }

    private void UseRevision_Click(object sender, RoutedEventArgs e)
    {
        if (ArtifactItems.SelectedItem is not ProjectArtifact artifact)
            return;
        Run(() =>
        {
            var revisions = store.ListRevisions(project.Id, artifact.Id);
            var picker = new ComboBox { ItemsSource = revisions.Select(revision => new RevisionOption(revision)).ToArray(), SelectedIndex = 0 };
            var attach = new Button { Content = "Add to draft", IsDefault = true, Margin = new Thickness(0, 12, 0, 0) };
            var panel = new StackPanel { Margin = new Thickness(14), Children =
                { new TextBlock { Text = "Choose the saved revision", Margin = new Thickness(0, 0, 0, 6) }, picker, attach } };
            var dialog = new Window
            {
                Owner = Window.GetWindow(this), Content = panel, Title = artifact.Title, Width = 370,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, Background = (System.Windows.Media.Brush)FindResource("Page"),
                Foreground = (System.Windows.Media.Brush)FindResource("Text")
            };
            attach.Click += (_, _) => dialog.DialogResult = picker.SelectedItem is RevisionOption;
            if (dialog.ShowDialog() == true && picker.SelectedItem is RevisionOption option)
                useRevision(artifact, option.Revision);
        });
    }

    private void ClearEvidence()
    {
        EvidenceItems.ItemsSource = null;
        RefreshButtons();
    }

    private void Source_Selected(object sender, SelectionChangedEventArgs e) => RefreshButtons();
    private void Evidence_Selected(object sender, SelectionChangedEventArgs e) => RefreshButtons();
    private void Artifact_Selected(object sender, SelectionChangedEventArgs e) => RefreshButtons();

    private void RefreshButtons()
    {
        if (!loaded || disposed)
            return;
        var idle = work is null && !writingReport;
        var selected = SourceItems.SelectedItem as SourceRow;
        ImportSourcesButton.IsEnabled = idle;
        UpdateSourceButton.IsEnabled = RemoveSourceButton.IsEnabled = idle && selected is not null;
        OpenSourceButton.IsEnabled = selected is not null;
        AnalyzeSourceButton.IsEnabled = selected?.Source.Extension is ".csv" or ".xlsx";
        SearchSourcesButton.IsEnabled = WriteReportButton.IsEnabled = idle && ScopeItems.Items.OfType<SourceRow>().Any(row => row.Included);
        OpenEvidenceButton.IsEnabled = EvidenceItems.SelectedItem is not null;
        OpenArtifactButton.IsEnabled = UseRevisionButton.IsEnabled = ArtifactItems.SelectedItem is not null;
        CancelProjectJob.Visibility = work is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Run(Action action)
    {
        if (disposed)
            return;
        try { action(); }
        catch (Exception error) when (IsProjectError(error)) { ProjectStatus.Text = error.Message; }
    }

    internal static bool IsProjectError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException
        or InvalidDataException or InvalidOperationException or SqliteException or FormatException or NotSupportedException;

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        work?.Cancel();
    }

    private sealed record SourceRow(ProjectSource Source)
    {
        public string Name => Source.Name;
        public string Detail => $"Revision {Source.Revision} · {Source.PassageCount} {(Source.PassageCount == 1 ? "excerpt" : "excerpts")}";
        public bool Included { get; set; }
    }

    private sealed record SearchRow(ResearchEvidence Evidence)
    {
        public string Heading => $"{Evidence.SourceName} · {Evidence.Locator}";
        public string Preview => Evidence.Text.Length > 220 ? Evidence.Text[..220] + "…" : Evidence.Text;
    }

    private sealed record RevisionOption(ArtifactRevision Revision)
    {
        public override string ToString() => $"Revision {Revision.Number} · {Revision.CreatedAt.LocalDateTime:g}";
    }
}
