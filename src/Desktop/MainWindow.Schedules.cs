using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private ProjectScheduleStore? projectSchedules;

    private void OpenProjectSchedules(ChatProject project)
    {
        if (researchStore is not { } research || store is not SqliteConversationStore sqlite)
            return;
        projectSchedules ??= new ProjectScheduleStore(sqlite, research);
        var existing = WorkspaceTabs.Items.OfType<ListBoxItem>().Select(item => item.Tag).OfType<WorkspaceTab>()
            .FirstOrDefault(tab => tab.Page is ProjectSchedulesView schedules && schedules.ProjectId == project.Id);
        if (existing is not null)
        {
            SelectWorkspaceTab(existing);
            return;
        }
        var view = new ProjectSchedulesView(project.Id, projectSchedules, research,
            () => WindowsProjectScheduleRegistration.EnsureRegistered(
                Environment.ProcessPath ?? throw new IOException("Arcanum executable path is unavailable."), DataDirectory),
            schedule => projectPermissions.Allows(schedule.ProjectId, ProjectCapability.Schedule, schedule.PermissionResource),
            grant: schedule => projectPermissions.Grant(schedule.ProjectId, ProjectCapability.Schedule, schedule.PermissionResource),
            openArtifact: id =>
            {
                if (research.GetArtifact(project.Id, id) is { } artifact)
                    OpenProjectArtifact(artifact);
            },
            revoke: schedule =>
            {
                foreach (var grant in projectPermissions.Grants().Where(item => item.ProjectId == schedule.ProjectId &&
                    item.Capability == ProjectCapability.Schedule && item.Resource == schedule.PermissionResource))
                    projectPermissions.Revoke(grant.Id);
            });
        workspaceFullView = true;
        SelectWorkspaceTab(AddWorkspaceTab($"Schedules · {project.Name}", view));
    }
}
