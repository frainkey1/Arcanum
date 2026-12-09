using System.Text;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public sealed partial class ProjectResearchStore
{
    internal string ScheduleConnectionString => connectionString;

    internal static bool ScheduledSourcesAvailable(SqliteConnection connection, SqliteTransaction transaction,
        Guid projectId, IReadOnlyList<Guid> sourceIds)
    {
        using var check = Command(connection, transaction, """
            SELECT 1 FROM research_sources WHERE project_id=$project AND id=$source AND removed=0;
            """, ("$project", projectId.ToString()), ("$source", ""));
        foreach (var id in sourceIds)
        {
            check.Parameters["$source"].Value = id.ToString();
            if (check.ExecuteScalar() is null)
                return false;
        }
        return true;
    }

    internal static string? BuildScheduledReport(SqliteConnection connection, SqliteTransaction transaction, ProjectSchedule schedule)
    {
        var content = new StringBuilder().Append("# ").AppendLine(schedule.Title).AppendLine();
        if (schedule.Message.Length > 0)
            content.AppendLine(schedule.Message).AppendLine();
        content.AppendLine("## Source digest").AppendLine()
            .AppendLine("Up to three indexed excerpts from the latest imported revision of each approved source.").AppendLine();
        using var excerpts = Command(connection, transaction, """
            SELECT s.name, e.revision, e.id, p.locator, p.text FROM research_sources s
            JOIN research_editions e ON e.source_id=s.id AND e.revision=s.current_revision
            JOIN research_passages p ON p.edition_id=e.id
            WHERE s.project_id=$project AND s.id=$source AND s.removed=0 ORDER BY p.id LIMIT 3;
            """, ("$project", schedule.ProjectId.ToString()), ("$source", ""));
        foreach (var id in schedule.SourceIds)
        {
            excerpts.Parameters["$source"].Value = id.ToString();
            using var rows = excerpts.ExecuteReader();
            if (!rows.Read())
                return null;
            content.Append("### ").Append(rows.GetString(0)).Append(" · revision ").AppendLine(rows.GetInt32(1).ToString())
                .Append("Edition ").AppendLine(rows.GetString(2)).AppendLine();
            do
            {
                content.Append("**").Append(rows.GetString(3).ReplaceLineEndings(" ")).AppendLine("**").AppendLine();
                foreach (var line in rows.GetString(4).Split('\n'))
                    content.Append("> ").AppendLine(line);
                content.AppendLine();
            } while (rows.Read());
        }
        return content.ToString();
    }

    internal static void SaveScheduledReport(SqliteConnection connection, SqliteTransaction transaction,
        ProjectSchedule schedule, string content, DateTimeOffset now)
    {
        ValidateArtifactContent(content);
        var artifactId = schedule.Id.ToString();
        var projectId = schedule.ProjectId.ToString();
        using var current = Command(connection, transaction, """
            SELECT r.number, r.content FROM artifact_revisions r JOIN project_artifacts a ON a.id=r.artifact_id
            WHERE a.id=$id AND a.project_id=$project AND a.kind='Report' AND a.reply_id IS NULL
            ORDER BY r.number DESC LIMIT 1;
            """, ("$id", artifactId), ("$project", projectId));
        var previous = 0;
        using (var reader = current.ExecuteReader())
        {
            if (reader.Read())
            {
                previous = reader.GetInt32(0);
                if (reader.GetString(1) == content)
                    return;
            }
        }
        using var write = Command(connection, transaction, previous == 0 ? """
            INSERT INTO project_artifacts(id, project_id, title, kind, reply_id, updated_at)
            VALUES($id, $project, $title, 'Report', NULL, $time);
            """ : """
            UPDATE project_artifacts SET title=$title, updated_at=$time WHERE id=$id AND project_id=$project;
            """, ("$id", artifactId), ("$project", projectId), ("$title", schedule.Title), ("$time", Timestamp(now)));
        write.ExecuteNonQuery();
        WriteRevision(connection, transaction, new(schedule.Id, previous + 1, content, now));
    }
}
