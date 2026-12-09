using Arcanum.LocalServices;
using Forms = System.Windows.Forms;

namespace Arcanum.Desktop;

internal static class ProjectScheduleDesktopNotifications
{
    public static async Task ShowAsync(IReadOnlyList<ProjectScheduleRun> runs)
    {
        if (runs.Count == 0)
            return;
        var first = runs.FirstOrDefault(run => run.Action == ProjectScheduleAction.Reminder && run.Status == ProjectScheduleStatus.Completed)
            ?? runs[^1];
        var detail = runs.Count == 1 ? first.Details : first.Details + $" Open Projects → Schedules to see all {runs.Count} updates.";
        using var icon = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Information, Text = "Arcanum schedules", Visible = true };
        icon.ShowBalloonTip(8000, first.Title, detail.Length <= 240 ? detail : detail[..237] + "…", Forms.ToolTipIcon.Info);
        await Task.Delay(TimeSpan.FromSeconds(8));
    }
}
