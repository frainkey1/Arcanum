using System.Diagnostics;
using System.IO;
using System.Xml.Linq;
using Arcanum.Core;
using Arcanum.LocalServices;

internal static class ProjectScheduleChecks
{
    public static async Task RunAsync(string directory)
    {
        var root = Path.Combine(directory, "schedules");
        CheckWindowsDefinition(root);
        var database = Path.Combine(root, "chats.sqlite3");
        var chat = new SqliteConversationStore(database);
        var research = new ProjectResearchStore(chat, root);
        var schedules = new ProjectScheduleStore(chat, research);
        var project = chat.CreateProject(new("Schedule fixture"));
        var other = chat.CreateProject(new("Unapproved project"));
        var fixture = Path.Combine(root, "fixture.txt");
        await File.WriteAllTextAsync(fixture, "First project source revision.");
        var source = await research.ImportSourceAsync(project.Id, fixture, CancellationToken.None);
        await File.WriteAllTextAsync(fixture, "Other project private fixture.");
        var unrelated = await research.ImportSourceAsync(other.Id, fixture, CancellationToken.None);
        var due = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var report = ProjectSchedule.Create(project.Id, "Project source digest", ProjectScheduleAction.RefreshReport,
            ProjectScheduleCadence.Daily, due, [source.Id]);
        schedules.Save(report);
        var forged = ProjectSchedule.Create(project.Id, "Cross-project digest", ProjectScheduleAction.RefreshReport,
            ProjectScheduleCadence.Daily, due, [unrelated.Id]);
        try
        {
            schedules.Save(forged);
            throw new Exception("A schedule accepted a source ID from a different project.");
        }
        catch (InvalidOperationException) { }

        chat = new SqliteConversationStore(database);
        research = new ProjectResearchStore(chat, root);
        schedules = new ProjectScheduleStore(chat, research);
        var approved = report.PermissionResource;
        Check(schedules.List(project.Id).Single().PermissionResource == approved && schedules.List(other.Id).Count == 0,
            "Restart must preserve exactly the approved project and source scope.");
        Check((report with { Cadence = ProjectScheduleCadence.Once }).PermissionResource != approved,
            "Permission must cover the approved recurrence as well as the action and source scope.");
        var permissions = new ProjectPermissionStore(root);
        var grant = permissions.Grant(project.Id, ProjectCapability.Schedule, approved);
        bool Allowed(ProjectSchedule saved) => permissions.Allows(saved.ProjectId, ProjectCapability.Schedule, saved.PermissionResource);
        var first = ProjectScheduleRunner.RunDue(schedules, Allowed, due).Single();
        Check(first.Status == ProjectScheduleStatus.Completed && first.ArtifactId is not null, "The approved report must run without a desktop window.");
        var artifactId = first.ArtifactId!.Value;
        Check(research.ListRevisions(project.Id, artifactId).Single().Content.Contains("First project source revision."),
            "The report must use the approved source content.");
        Check(ProjectScheduleRunner.RunDue(schedules, _ => true, due).Count == 0, "A second runner must not execute an already committed occurrence.");

        await File.WriteAllTextAsync(fixture, "Second project source revision.");
        await research.ImportSourceAsync(project.Id, fixture, CancellationToken.None, source);
        var second = ProjectScheduleRunner.RunDue(schedules, Allowed, due.AddDays(1)).Single();
        var revisions = research.ListRevisions(project.Id, artifactId);
        Check(second.ArtifactId == artifactId && revisions.Count == 2 && revisions[0].Content.Contains("Second project source revision."),
            "A source update must refresh the same artifact using the latest approved source revision.");
        var revokingProcess = new ProjectPermissionStore(root);
        await File.WriteAllTextAsync(fixture, "Third revision, protected by the revoked permission.");
        await research.ImportSourceAsync(project.Id, fixture, CancellationToken.None, research.ListSources(project.Id).Single());
        var checks = 0;
        var revoked = ProjectScheduleRunner.RunDue(schedules, saved =>
        {
            if (checks++ > 0)
                revokingProcess.Revoke(grant.Id);
            return Allowed(saved);
        }, due.AddDays(2)).Single();
        Check(revoked.Status == ProjectScheduleStatus.Blocked && research.ListRevisions(project.Id, artifactId).Count == 2,
            "Permission revoked between preparation and commit must block the artifact update.");

        var blockedNextRun = ProjectScheduleRunner.RunDue(schedules, Allowed, due.AddDays(3)).Single();
        Check(blockedNextRun.Status == ProjectScheduleStatus.Blocked && research.ListRevisions(project.Id, artifactId).Count == 2,
            "A later runner must re-read persisted permissions and record a blocked run after revocation.");

        var reminder = ProjectSchedule.Create(project.Id, "Review the draft", ProjectScheduleAction.Reminder,
            ProjectScheduleCadence.Once, due.AddDays(4), []);
        schedules.Save(reminder);
        schedules.SetPaused(project.Id, report.Id, true);
        var missed = ProjectScheduleRunner.RunDue(schedules, _ => true, due.AddDays(4).AddHours(3)).Single();
        Check(missed.Status == ProjectScheduleStatus.Missed, "An overdue reminder must show as missed without running an overdue action.");
        Check(schedules.ListHistory(project.Id, report.Id).Count == 4, "Pause must prevent new report runs.");
        schedules.Delete(project.Id, reminder.Id);
        Check(schedules.List(project.Id).Single().Id == report.Id, "Deleting a reminder must remove it from the schedule list.");
        await CheckHeadlessProcessAsync(Path.Combine(directory, "headless schedule"));
        Console.WriteLine("Project scheduling, source scope, report refresh, missed runs and revocation passed.");
    }

    private static async Task CheckHeadlessProcessAsync(string root)
    {
        var chat = new SqliteConversationStore(Path.Combine(root, "chats.sqlite3"));
        var research = new ProjectResearchStore(chat, root);
        var schedules = new ProjectScheduleStore(chat, research);
        var permissions = new ProjectPermissionStore(root);
        var project = chat.CreateProject(new("Closed app report fixture"));
        var fixture = Path.Combine(root, "report.txt");
        await File.WriteAllTextAsync(fixture, "Closed app runner source fixture.");
        var source = await research.ImportSourceAsync(project.Id, fixture, CancellationToken.None);
        var report = ProjectSchedule.Create(project.Id, "Closed app report", ProjectScheduleAction.RefreshReport,
            ProjectScheduleCadence.Once, DateTimeOffset.UtcNow.AddSeconds(-1), [source.Id]);
        schedules.Save(report);
        permissions.Grant(project.Id, ProjectCapability.Schedule, report.PermissionResource);

        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Arcanum.exe")) { UseShellExecute = false };
        start.ArgumentList.Add(WindowsProjectScheduleRegistration.RunnerOption);
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(root);
        using var runner = Process.Start(start) ?? throw new InvalidOperationException("The schedule fixture executable did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await runner.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!runner.HasExited)
                runner.Kill();
            throw new InvalidOperationException("The scheduled runner did not exit.");
        }
        Check(runner.ExitCode == 0, $"The scheduled runner exited with code {runner.ExitCode}.");
        var run = schedules.ListHistory(project.Id, report.Id).Single();
        Check(run.Status == ProjectScheduleStatus.Completed && run.ArtifactId == report.Id &&
            research.ListRevisions(project.Id, report.Id).Single().Content.Contains("Closed app runner source fixture."),
            "The same headless executable launched by Windows must write the approved report while the UI is closed.");
    }

    private static void CheckWindowsDefinition(string root)
    {
        var exe = Path.Combine(root, "Arcanum Desktop.exe");
        var data = Path.Combine(root, "Project data & schedules");
        var identity = "S-1-5-21-1-2-3-1001";
        var xml = WindowsProjectScheduleRegistration.BuildTaskDefinition(exe, data, identity, DateTimeOffset.UtcNow);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Check(xml.Descendants(ns + "Command").Single().Value == exe &&
            xml.Descendants(ns + "Arguments").Single().Value == $"--run-project-schedules --data-dir \"{data}\"",
            "The task must pass exactly the selected data directory to the headless app, including spaces and XML punctuation.");
        Check(xml.Descendants(ns + "LogonType").Single().Value == "InteractiveToken" &&
            xml.Descendants(ns + "RunLevel").Single().Value == "LeastPrivilege" &&
            xml.Descendants(ns + "UserId").All(element => element.Value == identity),
            "The task must use the current signed-in identity at least privilege.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
