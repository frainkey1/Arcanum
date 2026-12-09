using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal sealed partial class SkillsView : UserControl
{
    private const string NewMarkdown = """
        ---
        name:
        description:
        metadata:
          version: 1.0.0
        ---

        # Instructions

        """;

    private SkillLibrary? library;
    private LocalSkill? selected;
    private string savedMarkdown = "";
    private bool updating;

    internal SkillsView()
    {
        InitializeComponent();
    }

    internal SkillsView(SkillLibrary library) : this() => Initialize(library);

    internal void Initialize(SkillLibrary skillLibrary, string? workspaceName = null)
    {
        library = skillLibrary;
        if (workspaceName is not null)
        {
            SkillsTitle.Visibility = Visibility.Collapsed;
            SkillScopeDescription.Text = $"Skills installed here are available only in {workspaceName}.";
        }
        Run(() => Refresh(selected?.Id, selectFirst: true));
    }

    private bool HasEdits => MarkdownEditor.Text != savedMarkdown;

    private void SkillList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || SkillList.SelectedItem is not LocalSkill next)
            return;
        if (!ConfirmDiscard())
        {
            updating = true;
            SkillList.SelectedValue = selected?.Id;
            updating = false;
            return;
        }
        Run(() => ShowSkill(next));
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || !ConfirmDiscard())
            return;
        updating = true;
        try
        {
            SkillList.SelectedIndex = -1;
            ShowEditor(null, NewMarkdown);
            savedMarkdown = "";
            UpdateActions();
            StatusText.Text = "";
        }
        finally { updating = false; }
        MarkdownEditor.Focus();
        MarkdownEditor.CaretIndex = MarkdownEditor.Text.IndexOf("name:", StringComparison.Ordinal) + "name:".Length;
    }

    private void ImportFolder_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || !ConfirmDiscard())
            return;
        var picker = new OpenFolderDialog { Title = "Choose a folder containing SKILL.md" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            Run(() => ShowImported(library.ImportFolder(picker.FolderName)));
    }

    private void ImportArchive_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || !ConfirmDiscard())
            return;
        var picker = new OpenFileDialog { Title = "Import a skill ZIP", Filter = "Skill ZIP (*.zip)|*.zip" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            Run(() => ShowImported(library.ImportArchive(picker.FileName)));
    }

    private void ShowImported(LocalSkill imported)
    {
        Refresh(imported.Id);
        StatusText.Text = $"Imported {imported.Name}. Review its instructions and bundled files before enabling it.";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (library is null)
            return;
        Run(() =>
        {
            var saved = library.Save(selected?.Id, MarkdownEditor.Text);
            Refresh(saved.Id);
            StatusText.Text = $"Saved {saved.Name}.";
        });
    }

    private void Enable_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || selected is not { } skill || HasEdits)
            return;
        Run(() =>
        {
            library.SetEnabled(skill.Id, !skill.IsEnabled);
            Refresh(skill.Id);
            StatusText.Text = skill.IsEnabled ? $"Disabled {skill.Name}." : $"Enabled {skill.Name}.";
        });
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || selected is not { } skill || HasEdits)
            return;
        var picker = new SaveFileDialog { Title = "Export skill", FileName = $"{skill.Id}.zip", Filter = "Skill ZIP (*.zip)|*.zip" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            Run(() =>
            {
                library.Export(skill.Id, picker.FileName);
                StatusText.Text = $"Exported {skill.Name}.";
            });
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || selected is not { } skill || HasEdits)
            return;
        if (MessagePrompt.Show(Window.GetWindow(this), $"Remove “{skill.Name}” and its bundled files from the local library?",
                "Remove skill", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        Run(() =>
        {
            library.Remove(skill.Id);
            Refresh(null, selectFirst: true);
            StatusText.Text = $"Removed {skill.Name}.";
        });
    }

    private void MarkdownEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!updating && SaveButton is not null)
            UpdateActions();
    }

    private void BundleList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BundlePreview is null)
            return;
        if (library is null || selected is null || BundleList.SelectedItem is not string file)
        {
            BundlePreview.Clear();
            return;
        }
        try { BundlePreview.Text = library.ReadBundledText(selected.Id, file); }
        catch (Exception error) when (IsDisplayError(error)) { BundlePreview.Text = error.Message; }
    }

    private void Refresh(string? id, bool selectFirst = false)
    {
        var skills = library!.GetSkills();
        var next = skills.FirstOrDefault(skill => skill.Id == id) ?? (selectFirst ? skills.FirstOrDefault() : null);
        updating = true;
        try
        {
            SkillList.SelectedValuePath = nameof(LocalSkill.Id);
            SkillList.ItemsSource = skills;
            SkillList.SelectedItem = next;
            if (next is not null)
                ShowSkill(next);
            else
            {
                selected = null;
                savedMarkdown = "";
                MarkdownEditor.Clear();
                Editor.Visibility = Visibility.Collapsed;
                EmptyEditor.Visibility = Visibility.Visible;
            }
        }
        finally { updating = false; }
    }

    private void ShowSkill(LocalSkill skill)
    {
        var markdown = library!.ReadMarkdown(skill.Id);
        ShowEditor(skill, markdown);
        StatusText.Text = "";
    }

    private void ShowEditor(LocalSkill? skill, string markdown)
    {
        selected = skill;
        savedMarkdown = markdown;
        TitleText.Text = skill?.Name ?? "New skill";
        MarkdownEditor.Text = markdown;
        BundleList.ItemsSource = skill?.Files;
        BundlePanel.Visibility = skill is { Files.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        BundlePanel.Header = $"Bundled files ({skill?.Files.Count ?? 0})";
        BundleList.SelectedIndex = 0;
        Editor.Visibility = Visibility.Visible;
        EmptyEditor.Visibility = Visibility.Collapsed;
        UpdateActions();
    }

    private void UpdateActions()
    {
        SaveButton.IsEnabled = HasEdits;
        EnableButton.Content = selected?.IsEnabled == true ? "Disable" : "Enable";
        EnableButton.Visibility = ExportButton.Visibility = RemoveButton.Visibility =
            selected is null ? Visibility.Collapsed : Visibility.Visible;
        EnableButton.IsEnabled = ExportButton.IsEnabled = RemoveButton.IsEnabled = !HasEdits;
    }

    private bool ConfirmDiscard() => !HasEdits || new DeleteConfirmationDialog(Window.GetWindow(this),
        "Discard changes", "Discard your unsaved changes to SKILL.md?", title: "Unsaved skill",
        cancelAction: "Keep editing").ShowDialog() == true;

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsDisplayError(error)) { StatusText.Text = error.Message; }
    }

    private static bool IsDisplayError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException;
}
