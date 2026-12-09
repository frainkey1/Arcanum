using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public static class ProjectScheduleRunner
{
    public static IReadOnlyList<ProjectScheduleRun> RunDue(ProjectScheduleStore schedules, Func<ProjectSchedule, bool> permit,
        DateTimeOffset? now = null) => schedules.RunDue(permit, now ?? DateTimeOffset.UtcNow);
}

public sealed partial class ProjectScheduleStore
{
    private static readonly TimeSpan RunGrace = TimeSpan.FromMinutes(15);

    internal IReadOnlyList<ProjectScheduleRun> RunDue(Func<ProjectSchedule, bool> permit, DateTimeOffset now)
    {
        using var connection = Open();
        using var dueCommand = Command(connection, null, $"""
            SELECT {ScheduleFields} FROM project_schedules WHERE paused=0 AND next_run<=$now ORDER BY next_run;
            """, ("$now", Time(now)));
        var candidates = ReadSchedules(dueCommand);
        var results = new List<ProjectScheduleRun>();
        foreach (var candidate in candidates)
        {
            using var transaction = connection.BeginTransaction();
            using var currentCommand = Command(connection, transaction, $"""
                SELECT {ScheduleFields} FROM project_schedules WHERE id=$id AND paused=0 AND next_run<=$now;
                """, ("$id", candidate.Id.ToString()), ("$now", Time(now)));
            if (ReadSchedules(currentCommand).SingleOrDefault() is not { NextRun: { } due } schedule)
                continue;

            var period = schedule.Cadence switch
            {
                ProjectScheduleCadence.Daily => TimeSpan.FromDays(1),
                ProjectScheduleCadence.Weekly => TimeSpan.FromDays(7),
                _ => TimeSpan.Zero
            };
            var earlier = period == TimeSpan.Zero ? 0 : (now - due).Ticks / period.Ticks;
            var latest = due.AddTicks(earlier * period.Ticks);
            var next = period == TimeSpan.Zero ? (DateTimeOffset?)null : latest + period;
            var runs = new List<ProjectScheduleRun>(2);
            if (earlier > 0)
                runs.Add(CreateRun(schedule, due, now, ProjectScheduleStatus.Missed, $"{earlier} earlier scheduled {(earlier == 1 ? "occurrence was" : "occurrences were")} missed."));
            runs.Add(now - latest > RunGrace
                ? CreateRun(schedule, latest, now, ProjectScheduleStatus.Missed, "The Windows runner did not reach this occurrence in time.")
                : ExecuteOccurrence(connection, transaction, schedule, latest, now, permit));
            foreach (var run in runs)
                RecordRun(connection, transaction, run);
            using var advance = Command(connection, transaction, """
                UPDATE project_schedules SET next_run=$next, version=version+1 WHERE id=$id;
                """, ("$next", next is { } nextRun ? Time(nextRun) : null), ("$id", schedule.Id.ToString()));
            advance.ExecuteNonQuery();
            transaction.Commit();
            results.AddRange(runs);
        }
        return results;
    }

    private static ProjectScheduleRun ExecuteOccurrence(SqliteConnection connection, SqliteTransaction transaction,
        ProjectSchedule schedule, DateTimeOffset due, DateTimeOffset now, Func<ProjectSchedule, bool> permit)
    {
        ProjectScheduleRun Blocked(string details) => CreateRun(schedule, due, now, ProjectScheduleStatus.Blocked, details);
        const string permissionMessage = "The app-wide policy or this schedule’s exact project grant blocked the action.";
        transaction.Save("schedule_action");
        try
        {
            if (!permit(schedule))
                return Blocked(permissionMessage);
            if (schedule.Action == ProjectScheduleAction.Reminder)
                return CreateRun(schedule, due, now, ProjectScheduleStatus.Completed,
                    schedule.Message.Length == 0 ? schedule.Title : schedule.Message);
            if (ProjectResearchStore.BuildScheduledReport(connection, transaction, schedule) is not { } content)
                return Blocked("At least one approved source is no longer active in this project. Review the schedule’s sources.");
            if (!permit(schedule))
                return Blocked(permissionMessage);
            ProjectResearchStore.SaveScheduledReport(connection, transaction, schedule, content, now);
            if (!permit(schedule))
            {
                transaction.Rollback("schedule_action");
                return Blocked(permissionMessage);
            }
            return CreateRun(schedule, due, now, ProjectScheduleStatus.Completed, "Report refreshed from the approved project sources.", schedule.Id);
        }
        catch (Exception error) when (error is SqliteException or InvalidOperationException or IOException or UnauthorizedAccessException
                                    or System.Text.Json.JsonException)
        {
            transaction.Rollback("schedule_action");
            System.Diagnostics.Trace.TraceWarning("Project schedule execution failed ({0}).", error.GetType().Name);
            return CreateRun(schedule, due, now, ProjectScheduleStatus.Failed, "The saved action failed. Check permissions and project sources.");
        }
        finally { transaction.Release("schedule_action"); }
    }

    private static ProjectScheduleRun CreateRun(ProjectSchedule schedule, DateTimeOffset due, DateTimeOffset now,
        ProjectScheduleStatus status, string details, Guid? artifactId = null) =>
        new(schedule.Id, schedule.ProjectId, schedule.Title, schedule.Action, due, now, status, details, artifactId, schedule.PermissionResource);

    private static void RecordRun(SqliteConnection connection, SqliteTransaction transaction, ProjectScheduleRun run)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO project_schedule_runs(schedule_id, due, recorded_at, title, action, status, details, artifact_id)
            VALUES($id, $due, $now, $title, $action, $status, $details, $artifact);
            """, ("$id", run.ScheduleId.ToString()), ("$due", Time(run.Due)), ("$now", Time(run.RecordedAt)),
            ("$title", run.Title), ("$action", (int)run.Action), ("$status", (int)run.Status), ("$details", run.Details),
            ("$artifact", run.ArtifactId?.ToString()));
        command.ExecuteNonQuery();
    }
}
