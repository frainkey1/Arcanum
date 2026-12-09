using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private void ConfirmDeleteProject(ChatProject project)
    {
        PerformHistoryAction("Delete project", () =>
        {
            if (closing || Projects.GetProject(project.Id) is null || !FlushDraft())
                return;

            var tabs = WorkspaceTabs.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<WorkspaceTab>()
                .Where(tab => BelongsToProject(tab.Page, project.Id)).ToArray();
            if (cancellation is not null || LocalRuntimeBusy || detachedProjectJobs.Count > 0 ||
                tabs.Any(tab => tab.Page is TeamWorkspaceView { IsBusy: true } or ArtifactEditorView { IsBusy: true } or ProjectToolsView { IsBusy: true } ||
                    tab.Page is ProjectResearchView research && !research.JobCompletion.IsCompleted))
            {
                MessagePrompt.Show(this, "Stop or finish the current project work before deleting.", "Delete project",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            teamStore ??= new TeamWorkspaceStore(DataDirectory);
            var deletion = new ProjectDeletion(DataDirectory, teamStore);
            var folders = deletion.GetFolders(project.Id);
            var sources = researchStore?.ListProjectSnapshotFiles(project.Id) ?? [];
            var toolData = projectTools.GetSavedProjectFile(project.Id);
            var description = $"Delete “{project.Name}” and its team history, notes, and project settings? " +
                "Chats will be available in All chats. Existing attached folders and folders used by another project stay in place.";
            if (folders.Count > 0)
                description += $"\n\nThese project-created folders will move to the Recycle Bin.\n{string.Join("\n", folders)}";
            if (sources.Count > 0)
                description += $"\n\nMove {sources.Count:N0} imported source {(sources.Count == 1 ? "copy" : "copies")} to the Recycle Bin.";
            if (toolData is not null)
                description += "\n\nMove saved project tool proposals and results to the Recycle Bin.";
            if (new DeleteConfirmationDialog(this, "Delete project", description).ShowDialog() != true)
                return;

            try { deletion.Recycle(folders, toolData is null ? sources : [..sources, toolData]); }
            catch (OperationCanceledException)
            {
                ChatStatus.Text = "Project deletion stopped. Any folders already moved are in the Recycle Bin.";
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new IOException($"The project is still in Arcanum. Any files already moved are in the Recycle Bin.\n\n{error.Message}", error);
            }

            Projects.DeleteProject(project.Id);
            foreach (var key in conversationToolApprovals.Keys.Where(key => key.Project == project.Id).ToArray())
                conversationToolApprovals.Remove(key);
            projectPermissions.RevokeProject(project.Id);
            foreach (var tab in tabs)
                RemoveWorkspaceTab(tab, deletingProject: true);
            if (projectFilter?.Id == project.Id)
                SelectProject(null);
            else
                RefreshProjectResearchScope();
            foreach (var view in mediaInspector?.Items.OfType<TabItem>().Select(item => item.Content).OfType<WritingView>() ?? [])
                view.RefreshProjects();
            ChatStatus.Text = "Project deleted.";
        });
    }

    private static bool BelongsToProject(FrameworkElement page, Guid projectId) => page switch
    {
        TeamWorkspaceView team => team.ProjectId == projectId,
        ProjectResearchView research => research.ProjectId == projectId,
        ProjectSourceInspector source => source.ProjectId == projectId,
        ArtifactEditorView editor => editor.ProjectId == projectId,
        ProjectToolsView tools => tools.ProjectId == projectId,
        ProjectSchedulesView schedules => schedules.ProjectId == projectId,
        _ => false
    };
}
