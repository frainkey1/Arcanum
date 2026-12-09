using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

internal enum WritingOperation { Draft, Outline, Revise }

internal sealed record WritingRequest(Guid ProjectId, WritingOperation Operation, string Type, string Title,
    Guid? DocumentId, string Brief, string SourceKeywords);

internal partial class WritingView : UserControl
{
    private readonly IProjectStore projects;
    private readonly ProjectResearchStore documents;
    private readonly Func<ChatProject?> currentProject;
    private readonly Func<ChatProject?> createProject;
    private readonly Func<WritingRequest, CancellationToken, Task<string>> write;
    private CancellationTokenSource? job;

    internal WritingView(IProjectStore projects, ProjectResearchStore documents, Func<ChatProject?> currentProject,
        Func<ChatProject?> createProject, Func<WritingRequest, CancellationToken, Task<string>> write)
    {
        this.projects = projects;
        this.documents = documents;
        this.currentProject = currentProject;
        this.createProject = createProject;
        this.write = write;
        InitializeComponent();
        Loaded += (_, _) => ReadProjects();
    }

    internal void RefreshProjects() => ReadProjects();

    private void ReadProjects(Guid? choice = null)
    {
        try
        {
            var id = choice ?? (WritingProject.SelectedValue as Guid?) ?? currentProject()?.Id;
            var available = projects.ListProjects();
            WritingProject.ItemsSource = available;
            WritingProject.SelectedItem = available.FirstOrDefault(project => project.Id == id) ?? available.FirstOrDefault();
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            WritingStatus.Text = error.Message;
        }
    }

    private void NewProject_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (createProject() is { } project)
                ReadProjects(project.Id);
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            WritingStatus.Text = error.Message;
        }
    }

    private void Project_Changed(object sender, SelectionChangedEventArgs e) => ReadDocuments();

    private void ReadDocuments()
    {
        if (WritingDocument is null)
            return;
        try
        {
            var documentId = WritingDocument.SelectedValue as Guid?;
            WritingDocument.ItemsSource = WritingProject.SelectedItem is ChatProject project
                ? documents.ListArtifacts(project.Id).Where(artifact => artifact.Kind is "Writing" or "Note").ToArray()
                : [];
            WritingDocument.SelectedValue = documentId;
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            WritingStatus.Text = error.Message;
        }
    }

    private void Operation_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RunWriting is null)
            return;
        var operation = (WritingOperation)WritingTask.SelectedIndex;
        WritingTitleRow.Visibility = operation == WritingOperation.Revise ? Visibility.Collapsed : Visibility.Visible;
        WritingDocumentRow.Visibility = operation == WritingOperation.Revise ? Visibility.Visible : Visibility.Collapsed;
        RunWriting.Content = operation switch
        {
            WritingOperation.Outline => "Create outline",
            WritingOperation.Revise => "Revise document",
            _ => "Draft section"
        };
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (job is not null)
            return;
        if (WritingProject.SelectedItem is not ChatProject project)
        {
            WritingStatus.Text = "Choose or create a project to save your writing.";
            return;
        }
        var operation = (WritingOperation)WritingTask.SelectedIndex;
        var document = WritingDocument.SelectedItem as ProjectArtifact;
        var title = WritingTitle.Text.Trim();
        var brief = WritingBrief.Text.Trim();
        if (operation == WritingOperation.Revise ? document is null : title.Length == 0)
        {
            WritingStatus.Text = operation == WritingOperation.Revise
                ? "Choose a document to revise." : "Enter a document title.";
            return;
        }
        if (brief.Length == 0)
        {
            WritingStatus.Text = "Enter writing instructions.";
            return;
        }

        using var source = new CancellationTokenSource();
        job = source;
        WritingFields.IsEnabled = RunWriting.IsEnabled = false;
        StopWriting.IsEnabled = true;
        WritingStatus.Text = "Writing…";
        WritingJobProgress.Value = 0;
        WritingJobProgress.IsIndeterminate = true;
        WritingJobProgress.Visibility = Visibility.Visible;
        try
        {
            var type = (string)((ComboBoxItem)WritingType.SelectedItem).Content;
            WritingStatus.Text = await write(new(project.Id, operation, type, title, document?.Id,
                brief, WritingSources.Text.Trim()), source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            WritingStatus.Text = "Writing stopped.";
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            WritingStatus.Text = error.Message;
        }
        finally
        {
            job = null;
            WritingFields.IsEnabled = RunWriting.IsEnabled = true;
            StopWriting.IsEnabled = false;
            WritingJobProgress.Visibility = Visibility.Collapsed;
            ReadDocuments();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => job?.Cancel();
}

