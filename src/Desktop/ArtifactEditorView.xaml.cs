using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class ArtifactEditorView : UserControl, IDisposable
{
    private readonly ProjectResearchStore store;
    private readonly ProjectArtifact artifact;
    private readonly string previewDataFolder;
    private ArtifactRevision? latest;
    private string draft = "";
    private string baseline = "";
    private bool changingDocument;
    private bool working;
    private bool disposed;
    private EditorMode mode;
    private string? previewAddress;
    private byte[]? previewBytes;
    private ulong previewNavigation;
    private TaskCompletionSource? previewReady;

    private enum EditorMode { Document, Comparison, Preview }

    public ArtifactEditorView(ProjectResearchStore store, ProjectArtifact artifact, int? revision = null, string? previewDataFolder = null)
    {
        this.store = store;
        this.artifact = artifact;
        this.previewDataFolder = previewDataFolder ?? Path.Combine(
            App.DefaultDataDirectory, "ArtifactPreview");
        InitializeComponent();
        ArtifactTitle.Text = Title;
        LoadRevisions(revision);
    }

    public string Title => artifact.Title;
    internal Guid ArtifactId => artifact.Id;
    internal Guid ProjectId => artifact.ProjectId;
    internal bool IsBusy => working;
    internal bool CanReloadWritingRevision => !working && !HasUnsavedChanges;
    internal void ReloadWritingRevision() => LoadRevisions();

    internal void ShowAnalysisOrigin(string recipe, Button source)
    {
        var text = new TextBlock { Text = recipe, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };
        AnalysisDetails.Content = new StackPanel { Children = { text, source } };
        AnalysisDetails.Visibility = Visibility.Visible;
    }

    public bool HasUnsavedChanges => latest is not null && draft.ReplaceLineEndings("\n") != baseline;

    private ArtifactRevision? SelectedRevision => (RevisionPicker.SelectedItem as RevisionChoice)?.Revision;

    private bool ShowingCurrent => SelectedRevision is { } selected && selected.Number == latest?.Number;

    private string VisibleContent => ShowingCurrent ? draft : SelectedRevision?.Content ?? "";

    public bool ConfirmClose()
    {
        if (working)
        {
            Feedback.Text = "Wait for the current preview or export to finish.";
            return false;
        }
        if (!HasUnsavedChanges)
            return true;

        var choice = MessagePrompt.Show(Window.GetWindow(this), $"Save the edits to “{Title}” before closing?", "Unsaved artifact edits",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return choice == MessageBoxResult.No || choice == MessageBoxResult.Yes && Save(draft);
    }

    private void LoadRevisions(int? number = null)
    {
        var revisions = store.ListRevisions(artifact.ProjectId, artifact.Id).OrderByDescending(revision => revision.Number).ToArray();
        latest = revisions.FirstOrDefault();
        draft = latest?.Content ?? "";
        baseline = draft.ReplaceLineEndings("\n");
        var rows = revisions.Select(revision => new RevisionChoice(revision, revision.Number == latest?.Number)).ToArray();
        changingDocument = true;
        try
        {
            RevisionPicker.ItemsSource = rows;
            RevisionPicker.SelectedItem = rows.FirstOrDefault(row => row.Revision.Number == number) ?? rows.FirstOrDefault();
        }
        finally
        {
            changingDocument = false;
        }
        ShowDocument();
        Feedback.Text = latest is null ? "This artifact has no available revisions." :
            number is not null && SelectedRevision?.Number != number ? $"Revision {number} is unavailable. Showing the latest revision." : "";
        ReloadButton.Visibility = Visibility.Collapsed;
    }

    private void Revision_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (changingDocument)
            return;
        Feedback.Text = "";
        ShowDocument();
    }

    private void ShowDocument()
    {
        changingDocument = true;
        try
        {
            var content = VisibleContent;
            if (DocumentText.Text != content)
                DocumentText.Text = content;
        }
        finally
        {
            changingDocument = false;
        }
        ShowMode(EditorMode.Document);
    }

    private void ShowMode(EditorMode next)
    {
        mode = next;
        DocumentText.Visibility = next == EditorMode.Document ? Visibility.Visible : Visibility.Collapsed;
        Comparison.Visibility = next == EditorMode.Comparison ? Visibility.Visible : Visibility.Collapsed;
        PreviewPanel.Visibility = next == EditorMode.Preview ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    private void UpdateControls()
    {
        var selected = SelectedRevision is not null;
        var current = ShowingCurrent;
        var editable = current && !working;
        var dirty = HasUnsavedChanges;
        RevisionPicker.IsEnabled = selected && !working;
        DocumentText.IsReadOnly = !editable;
        SaveButton.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = editable && dirty;
        CompareButton.Visibility = RestoreButton.Visibility = selected && !current ? Visibility.Visible : Visibility.Collapsed;
        CompareButton.IsEnabled = RestoreButton.IsEnabled = selected && !current && !working;
        PreviewButton.IsEnabled = CopyButton.IsEnabled = ExportButton.IsEnabled = selected && !working;
        ReloadButton.IsEnabled = !working;
        PreviewButton.Content = mode == EditorMode.Preview ? "Show _text" : "_Preview";
        CompareButton.Content = mode == EditorMode.Comparison ? "Close co_mparison" : "Co_mpare";
        RevisionStatus.Text = !selected ? "" : current
            ? dirty ? "Unsaved edits" : "Editable"
            : dirty ? "Read only · Current revision has unsaved edits" : "Read only";
    }

    private void Document_Changed(object sender, TextChangedEventArgs e)
    {
        if (changingDocument || latest is null || !ShowingCurrent)
            return;
        draft = DocumentText.Text;
        UpdateControls();
    }

    private void Document_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control && SaveButton.IsEnabled)
        {
            e.Handled = true;
            Save(draft);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save(draft);

    private bool Save(string content, bool restoring = false)
    {
        if (latest is null || working)
            return false;
        try
        {
            var saved = store.SaveArtifactRevision(artifact.ProjectId, artifact.Id, content, latest.Number);
            LoadRevisions(saved.Number);
            Feedback.Text = restoring ? $"Restored as revision {saved.Number}." : $"Saved revision {saved.Number}.";
            return true;
        }
        catch (InvalidOperationException error)
        {
            ReloadButton.Visibility = Visibility.Visible;
            Feedback.Text = error.Message;
        }
        catch (Exception error) when (error is ArgumentException or SqliteException or IOException or InvalidDataException)
        {
            Feedback.Text = $"The revision could not be saved. {error.Message}";
        }
        return false;
    }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (HasUnsavedChanges && MessagePrompt.Show(Window.GetWindow(this), "Reload the stored revisions and discard the current edits?",
            "Reload artifact revisions", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try { LoadRevisions(); }
        catch (SqliteException error) { Feedback.Text = $"Revisions could not be reloaded. {error.Message}"; }
    }

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        if (mode == EditorMode.Comparison)
        {
            ShowDocument();
            return;
        }
        if (latest is not { } current || SelectedRevision is not { } older || older.Number == current.Number)
            return;
        OlderHeading.Text = $"Revision {older.Number}";
        OlderText.Text = older.Content;
        CurrentHeading.Text = $"Revision {current.Number} · Current saved";
        CurrentText.Text = current.Content;
        Feedback.Text = "";
        ShowMode(EditorMode.Comparison);
    }

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRevision is not { } older || latest is not { } current || older.Number == current.Number)
            return;
        if (older.Content == current.Content)
        {
            Feedback.Text = "The current revision already has this content.";
            return;
        }
        if (HasUnsavedChanges && MessagePrompt.Show(Window.GetWindow(this), "Restore this revision and discard the current unsaved edits?",
            "Restore artifact revision", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        Save(older.Content, restoring: true);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(VisibleContent);
            Feedback.Text = "Artifact content copied.";
        }
        catch (ExternalException) { Feedback.Text = "The clipboard is busy. Try again."; }
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (mode == EditorMode.Preview)
        {
            ShowDocument();
            Feedback.Text = "";
            return;
        }
        var content = VisibleContent;
        await RunPreviewOperationAsync("Opening the local print preview…", async () =>
        {
            await LoadPrintPreviewAsync(content);
            Feedback.Text = "";
        });
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var fileName = string.Concat(Title.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        var dialog = new SaveFileDialog
        {
            Title = "Export artifact",
            FileName = fileName.Length == 0 ? "Artifact" : fileName[..Math.Min(110, fileName.Length)],
            Filter = (artifact.Kind == "Analysis" ? "CSV (*.csv)|*.csv|" : "") +
                "Markdown (*.md)|*.md|Plain text (*.txt)|*.txt|HTML (*.html)|*.html|Word document (*.docx)|*.docx|PDF (*.pdf)|*.pdf",
            DefaultExt = artifact.Kind == "Analysis" ? ".csv" : ".md",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var content = VisibleContent;
        var path = dialog.FileName;
        await RunPreviewOperationAsync("Exporting artifact…", async () =>
        {
            if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                await ExportPdfAsync(path, content);
            else
                await Task.Run(() => ArtifactExports.Write(path, Title, content));
            Feedback.Text = $"Saved to {path}";
        });
    }

    internal async Task ExportPdfAsync(string path, string content)
    {
        var browser = await LoadPrintPreviewAsync(content);
        var options = browser.Environment.CreatePrintSettings();
        options.ShouldPrintHeaderAndFooter = false;
        options.MarginTop = options.MarginRight = options.MarginBottom = options.MarginLeft = 0.75;
        using var pdf = await browser.PrintToPdfStreamAsync(options);
        ArtifactExports.WritePdf(path, pdf);
    }

    private async Task RunPreviewOperationAsync(string message, Func<Task> operation)
    {
        working = true;
        Feedback.Text = message;
        UpdateControls();
        try { await operation(); }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowDocument();
            Feedback.Text = "The local print preview requires Microsoft Edge WebView2 Runtime. Markdown, text, HTML, and Word exports are available.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or TimeoutException
            or InvalidOperationException or NotSupportedException or ArgumentException or InvalidDataException)
        {
            ShowDocument();
            Feedback.Text = $"Could not finish. {error.Message}";
        }
        finally
        {
            working = false;
            if (!disposed)
                UpdateControls();
        }
    }

    private async Task<CoreWebView2> LoadPrintPreviewAsync(string content)
    {
        ShowMode(EditorMode.Preview);
        var browser = PreviewPage.CoreWebView2;
        if (browser is null)
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: previewDataFolder,
                options: new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--disable-background-networking" });
            ObjectDisposedException.ThrowIf(disposed, this);
            await PreviewPage.EnsureCoreWebView2Async(environment);
            ObjectDisposedException.ThrowIf(disposed, this);
            browser = PreviewPage.CoreWebView2 ?? throw new InvalidOperationException("The local print preview did not start.");
            ConfigurePrintPreview(browser);
        }

        previewAddress = $"https://artifact-preview.invalid/{Guid.NewGuid():N}";
        previewBytes = Encoding.UTF8.GetBytes(ArtifactExports.ToHtml(Title, content));
        previewReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        previewNavigation = 0;
        browser.Navigate(previewAddress);
        try { await previewReady.Task.WaitAsync(TimeSpan.FromSeconds(25)); }
        finally
        {
            previewAddress = null;
            previewBytes = null;
            previewReady = null;
        }
        return browser;
    }

    private void ConfigurePrintPreview(CoreWebView2 browser)
    {
        var settings = browser.Settings;
        settings.IsScriptEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        browser.NewWindowRequested += (_, args) => args.Handled = true;
        browser.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
        browser.FrameNavigationStarting += (_, args) => args.Cancel = true;
        browser.NavigationStarting += (_, args) =>
        {
            args.Cancel = args.Uri != previewAddress;
            if (!args.Cancel)
                previewNavigation = args.NavigationId;
        };
        browser.NavigationCompleted += (_, args) =>
        {
            if (previewReady is not { } ready || args.NavigationId != previewNavigation)
                return;
            if (args.IsSuccess)
                ready.TrySetResult();
            else
                ready.TrySetException(new IOException($"Local preview could not load ({args.WebErrorStatus})."));
        };
        browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        browser.WebResourceRequested += (_, args) =>
        {
            if (args.Request.Uri == previewAddress && args.ResourceContext == CoreWebView2WebResourceContext.Document && previewBytes is { } bytes)
                args.Response = browser.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                    "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
            else
                args.Response = browser.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        previewReady?.TrySetException(new ObjectDisposedException(nameof(ArtifactEditorView)));
        PreviewPage.Dispose();
    }

    private sealed record RevisionChoice(ArtifactRevision Revision, bool IsCurrent)
    {
        public string Label => IsCurrent ? $"Revision {Revision.Number} · Current" : $"Revision {Revision.Number} · {Revision.CreatedAt.ToLocalTime():g}";
    }
}
