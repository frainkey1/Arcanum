using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;

namespace Arcanum.Desktop;

internal partial class ProjectDialog : Window
{
    public ProjectDialog(Window owner, ChatProject? project = null)
    {
        InitializeComponent();
        Owner = owner;
        if (project is null)
            return;

        Title = "Edit project";
        SaveButton.Content = "Save changes";
        ProjectNameInput.Text = project.Name;
        InstructionsInput.Text = project.Instructions;
        SummaryInput.Text = project.Summary;
        ReviewedMemoryInput.Text = project.ReviewedMemory;
    }

    public ProjectDetails? Details { get; private set; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowAppearance.MatchCaptionToContent(this);
    }

    private void ProjectName_Changed(object sender, TextChangedEventArgs e)
    {
        if (ValidationMessage is not null && !string.IsNullOrWhiteSpace(ProjectNameInput.Text))
            ValidationMessage.Visibility = Visibility.Collapsed;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = ProjectNameInput.Text.Trim();
        if (name.Length == 0)
        {
            ValidationMessage.Visibility = Visibility.Visible;
            ProjectNameInput.Focus();
            return;
        }

        Details = new(name, InstructionsInput.Text, SummaryInput.Text, ReviewedMemoryInput.Text);
        DialogResult = true;
    }
}
