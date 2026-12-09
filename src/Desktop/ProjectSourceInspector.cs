using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal sealed class ProjectSourceInspector : UserControl
{
    private readonly ProjectResearchStore store;
    private readonly Guid projectId;
    private readonly ComboBox revisions;
    private readonly ListBox passages;
    private readonly TextBox excerpt;
    private readonly TextBlock status;

    internal Guid ProjectId => projectId;

    internal ProjectSourceInspector(ProjectResearchStore store, Guid projectId, Guid sourceId,
        ResearchEvidence? evidence, Action<ResearchEvidence> saveAsNote)
    {
        this.store = store;
        this.projectId = projectId;
        var editions = store.ListSourceRevisions(projectId, sourceId);
        var heading = new TextBlock
        {
            Text = editions.FirstOrDefault()?.Name ?? "Source revision",
            FontSize = 17, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level1);
        status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Resource("Muted"), Margin = new Thickness(0, 4, 0, 6) };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        revisions = new ComboBox
        {
            ItemsSource = editions.Select(item => new EditionRow(item, editions[0].Revision)).ToArray(),
            DisplayMemberPath = nameof(EditionRow.Label), HorizontalAlignment = HorizontalAlignment.Left,
            MinWidth = 120, Margin = new Thickness(0, 5, 0, 3)
        };
        AutomationProperties.SetName(revisions, "Source revision");
        var save = new Button { Content = "Save source copy…", Margin = new Thickness(0, 3, 5, 4) };
        var note = new Button { Content = "Save excerpt as note", Margin = new Thickness(0, 3, 0, 4) };
        save.Click += async (_, _) => await SaveSourceAsync(save);
        passages = new ListBox
        {
            DisplayMemberPath = nameof(PassageRow.Label), Background = Resource("Panel"), Foreground = Resource("Text"),
            BorderBrush = Resource("Line"), MaxHeight = 125, Margin = new Thickness(0, 0, 0, 6)
        };
        AutomationProperties.SetName(passages, "Source excerpts and locators");
        excerpt = new TextBox
        {
            IsReadOnly = true, Background = Resource("Panel"), Foreground = Resource("Text"), BorderBrush = Resource("Line"),
            TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(7), AcceptsReturn = true
        };
        AutomationProperties.SetName(excerpt, "Exact extracted excerpt");
        passages.SelectionChanged += (_, _) =>
        {
            var selected = (passages.SelectedItem as PassageRow)?.Evidence;
            excerpt.Text = selected?.Text ?? "";
            note.IsEnabled = selected is not null;
        };
        note.Click += (_, _) =>
        {
            if (passages.SelectedItem is PassageRow row)
                saveAsNote(row.Evidence);
        };

        var bar = new WrapPanel { Children = { save, note } };
        var header = new StackPanel { Children = { heading, revisions, status, bar, passages } };
        DockPanel.SetDock(header, Dock.Top);
        Content = new DockPanel { Margin = new Thickness(10), Children = { header, excerpt } };
        revisions.SelectionChanged += (_, _) => ShowEdition(evidence);
        revisions.SelectedItem = revisions.Items.OfType<EditionRow>()
            .FirstOrDefault(item => item.Source.EditionId == evidence?.EditionId) ?? revisions.Items.OfType<EditionRow>().FirstOrDefault();
        if (revisions.SelectedItem is null)
        {
            status.Text = "The source revision is unavailable.";
            save.IsEnabled = note.IsEnabled = false;
        }
    }

    private void ShowEdition(ResearchEvidence? initial)
    {
        if (revisions.SelectedItem is not EditionRow edition)
            return;
        try
        {
            var source = edition.Source;
            var current = store.ReadPassages(projectId, source.EditionId);
            var initialEvidence = initial?.EditionId == source.EditionId ? initial : null;
            if (initialEvidence is not null && current.All(item => item.PassageId != initialEvidence.PassageId))
                current = [initialEvidence, .. current];
            var rows = current.Select(item => new PassageRow(item)).ToArray();
            passages.ItemsSource = rows;
            passages.SelectedItem = rows.FirstOrDefault(row => row.Evidence.PassageId == initialEvidence?.PassageId)
                ?? rows.FirstOrDefault();
            status.Text = source.Removed ? "Removed from search. This revision remains available to citations."
                : source.Revision < edition.CurrentRevision ? "A newer revision is indexed. This is the original cited edition."
                : $"{source.PassageCount} excerpts in the indexed revision.";
            if (rows.Length < source.PassageCount)
                status.Text += $" Showing {rows.Length}. Use project search to find other passages.";
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error)) { status.Text = error.Message; }
    }

    private async Task SaveSourceAsync(Button button)
    {
        if (revisions.SelectedItem is not EditionRow edition)
            return;
        var dialog = new SaveFileDialog { FileName = Path.ChangeExtension(edition.Source.Name, edition.Source.Extension), OverwritePrompt = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        button.IsEnabled = false;
        var staged = dialog.FileName + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            var path = store.GetSnapshotPath(projectId, edition.Source.EditionId);
            await Task.Run(() =>
            {
                File.Copy(path, staged);
                File.Move(staged, dialog.FileName, overwrite: true);
            });
            status.Text = "Source copy saved.";
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error)) { status.Text = error.Message; }
        finally
        {
            try { File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            button.IsEnabled = true;
        }
    }

    private static Brush Resource(string key) => (Brush)Application.Current.FindResource(key);

    private sealed record EditionRow(ProjectSource Source, int CurrentRevision)
    {
        public string Label => $"Revision {Source.Revision} · {Source.ImportedAt.LocalDateTime:d}";
    }

    private sealed record PassageRow(ResearchEvidence Evidence)
    {
        public string Label => Evidence.Locator;
    }
}
