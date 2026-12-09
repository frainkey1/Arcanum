using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public enum ProjectScheduleAction { Reminder, RefreshReport }
public enum ProjectScheduleCadence { Once, Daily, Weekly }
public enum ProjectScheduleStatus { Completed, Missed, Blocked, Failed }

public sealed record ProjectSchedule(Guid Id, Guid ProjectId, string Title, string Message, ProjectScheduleAction Action,
    ProjectScheduleCadence Cadence, DateTimeOffset? NextRun, bool Paused, IReadOnlyList<Guid> SourceIds, int Version)
{
    public static ProjectSchedule Create(Guid projectId, string title, ProjectScheduleAction action,
        ProjectScheduleCadence cadence, DateTimeOffset due, IReadOnlyList<Guid> sourceIds, string message = "") =>
        new(Guid.NewGuid(), projectId, title, message, action, cadence, due, false, sourceIds, 0);

    public string PermissionResource => $"{Title.Trim()} · schedule {Id:N} / {Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        ProjectId, Title = Title.Trim(), Message = Message.Trim(), Action, Cadence, SourceIds = SourceIds.Order().ToArray(),
        Time = Cadence switch
        {
            ProjectScheduleCadence.Once => NextRun?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ProjectScheduleCadence.Weekly => $"{NextRun?.UtcDateTime.DayOfWeek} {NextRun?.UtcDateTime.TimeOfDay:c}",
            _ => NextRun?.UtcDateTime.TimeOfDay.ToString("c", CultureInfo.InvariantCulture)
        }
    })))}";
}

public sealed record ProjectScheduleRun(Guid ScheduleId, Guid ProjectId, string Title, ProjectScheduleAction Action,
    DateTimeOffset Due, DateTimeOffset RecordedAt, ProjectScheduleStatus Status, string Details, Guid? ArtifactId,
    string? PermissionResource = null);

public sealed partial class ProjectScheduleStore
{
    public const int MaximumSources = 24;
    private const string ScheduleFields = "id, project_id, title, message, action, cadence, next_run, paused, sources, version";
    private readonly string connectionString;

    public ProjectScheduleStore(SqliteConversationStore chatStore, ProjectResearchStore research)
    {
        connectionString = chatStore.ResearchConnectionString;
        if (!string.Equals(connectionString, research.ScheduleConnectionString, StringComparison.Ordinal))
            throw new ArgumentException("Research and schedules must use the same project database.", nameof(research));
        using var connection = Open();
        using var setup = Command(connection, null, """
            CREATE TABLE IF NOT EXISTS project_schedules (
                id TEXT NOT NULL PRIMARY KEY,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                title TEXT NOT NULL, message TEXT NOT NULL, action INTEGER NOT NULL, cadence INTEGER NOT NULL,
                next_run TEXT, paused INTEGER NOT NULL, sources TEXT NOT NULL, version INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS schedules_due ON project_schedules(paused, next_run);
            CREATE INDEX IF NOT EXISTS schedules_project ON project_schedules(project_id);
            CREATE TABLE IF NOT EXISTS project_schedule_runs (
                id INTEGER PRIMARY KEY,
                schedule_id TEXT NOT NULL REFERENCES project_schedules(id) ON DELETE CASCADE,
                due TEXT NOT NULL, recorded_at TEXT NOT NULL, title TEXT NOT NULL, action INTEGER NOT NULL,
                status INTEGER NOT NULL, details TEXT NOT NULL, artifact_id TEXT
            );
            CREATE INDEX IF NOT EXISTS schedules_history ON project_schedule_runs(schedule_id, recorded_at DESC, due DESC);
            """);
        setup.ExecuteNonQuery();
    }

    public IReadOnlyList<ProjectSchedule> List(Guid projectId)
    {
        using var connection = Open();
        using var command = Command(connection, null, $"""
            SELECT {ScheduleFields} FROM project_schedules WHERE project_id=$project ORDER BY title COLLATE NOCASE, id;
            """, ("$project", projectId.ToString()));
        return ReadSchedules(command);
    }

    public ProjectSchedule Save(ProjectSchedule schedule)
    {
        schedule = schedule with { Title = schedule.Title.Trim(), Message = schedule.Message.Trim(), SourceIds = schedule.SourceIds.Order().ToArray() };
        Validate(schedule);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (!ProjectResearchStore.ScheduledSourcesAvailable(connection, transaction, schedule.ProjectId, schedule.SourceIds))
            throw new InvalidOperationException("Choose active sources from this project.");
        using var command = Command(connection, transaction, """
            INSERT INTO project_schedules(id, project_id, title, message, action, cadence, next_run, paused, sources, version)
            VALUES($id, $project, $title, $message, $action, $cadence, $run, $paused, $sources, 1)
            ON CONFLICT(id) DO UPDATE SET title=$title, message=$message, action=$action, cadence=$cadence,
                next_run=$run, paused=$paused, sources=$sources, version=version+1
            WHERE project_id=$project AND version=$version;
            """, ("$id", schedule.Id.ToString()), ("$project", schedule.ProjectId.ToString()), ("$title", schedule.Title),
            ("$message", schedule.Message), ("$action", (int)schedule.Action), ("$cadence", (int)schedule.Cadence),
            ("$run", schedule.NextRun is { } run ? Time(run) : null), ("$paused", schedule.Paused),
            ("$sources", JsonSerializer.Serialize(schedule.SourceIds)), ("$version", schedule.Version));
        if (schedule.Version > 0 && !HasSchedule(connection, transaction, schedule.ProjectId, schedule.Id))
            throw new InvalidOperationException("This schedule was deleted. Refresh the schedule list.");
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("This schedule changed. Refresh the schedule list and try again.");
        transaction.Commit();
        return schedule with { Version = schedule.Version + 1 };
    }

    public void SetPaused(Guid projectId, Guid id, bool paused)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            UPDATE project_schedules SET paused=$paused, version=version+1 WHERE project_id=$project AND id=$id AND next_run IS NOT NULL;
            """, ("$project", projectId.ToString()), ("$id", id.ToString()), ("$paused", paused));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("This schedule is no longer pending.");
    }

    public void Delete(Guid projectId, Guid id)
    {
        using var connection = Open();
        using var command = Command(connection, null, "DELETE FROM project_schedules WHERE project_id=$project AND id=$id;",
            ("$project", projectId.ToString()), ("$id", id.ToString()));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ProjectScheduleRun> ListHistory(Guid projectId, Guid id)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT r.title, r.action, r.due, r.recorded_at, r.status, r.details, r.artifact_id
            FROM project_schedule_runs r JOIN project_schedules s ON s.id=r.schedule_id
            WHERE s.project_id=$project AND s.id=$id ORDER BY r.recorded_at DESC, r.due DESC LIMIT 100;
            """, ("$project", projectId.ToString()), ("$id", id.ToString()));
        using var rows = command.ExecuteReader();
        var result = new List<ProjectScheduleRun>();
        while (rows.Read())
            result.Add(new(id, projectId, rows.GetString(0), (ProjectScheduleAction)rows.GetInt32(1), ParseTime(rows.GetString(2)),
                ParseTime(rows.GetString(3)), (ProjectScheduleStatus)rows.GetInt32(4), rows.GetString(5),
                rows.IsDBNull(6) ? null : Guid.Parse(rows.GetString(6))));
        return result;
    }

    private static void Validate(ProjectSchedule schedule)
    {
        if (schedule.Id == Guid.Empty || schedule.ProjectId == Guid.Empty || schedule.Version < 0 || schedule.Title.Length is < 1 or > 100 ||
            schedule.Title.Any(char.IsControl) || schedule.Message.Length > 500 || schedule.Message.Contains('\0'))
            throw new ArgumentException("Enter a single-line title of up to 100 characters and optional details of up to 500 characters.");
        if (!Enum.IsDefined(schedule.Action) || !Enum.IsDefined(schedule.Cadence) || schedule.NextRun is null ||
            schedule.NextRun.Value.Year is < 2000 or > 9980)
            throw new ArgumentException("Choose a supported schedule and start time.");
        if (schedule.SourceIds.Distinct().Count() != schedule.SourceIds.Count ||
            (schedule.Action == ProjectScheduleAction.Reminder ? schedule.SourceIds.Count != 0 :
                schedule.SourceIds.Count is < 1 or > MaximumSources))
            throw new ArgumentException($"A report refresh requires 1–{MaximumSources} distinct project sources. Reminders do not use sources.");
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static bool HasSchedule(SqliteConnection connection, SqliteTransaction transaction, Guid projectId, Guid id)
    {
        using var check = Command(connection, transaction, "SELECT 1 FROM project_schedules WHERE id=$id AND project_id=$project;",
            ("$id", id.ToString()), ("$project", projectId.ToString()));
        return check.ExecuteScalar() is not null;
    }

    private static List<ProjectSchedule> ReadSchedules(SqliteCommand command)
    {
        using var rows = command.ExecuteReader();
        var result = new List<ProjectSchedule>();
        while (rows.Read())
            result.Add(new(Guid.Parse(rows.GetString(0)), Guid.Parse(rows.GetString(1)), rows.GetString(2), rows.GetString(3),
                (ProjectScheduleAction)rows.GetInt32(4), (ProjectScheduleCadence)rows.GetInt32(5),
                rows.IsDBNull(6) ? null : ParseTime(rows.GetString(6)), rows.GetBoolean(7),
                JsonSerializer.Deserialize<Guid[]>(rows.GetString(8))!, rows.GetInt32(9)));
        return result;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static string Time(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset ParseTime(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);
}
