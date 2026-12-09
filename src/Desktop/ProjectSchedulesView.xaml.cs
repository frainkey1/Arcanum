using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Data.Sqlite;

namespace Arcanum.Desktop;

public partial class ProjectSchedulesView : UserControl
{
    private const string LocalDateFormat = "yyyy-MM-dd HH:mm";
    private readonly Guid projectId;
    private readonly ProjectScheduleStore schedules;
    private readonly ProjectResearchStore research;
    private readonly Action registerRunner;
    private readonly Func<ProjectSchedule, bool> permit;
    private readonly Action<ProjectSchedule>? grant;
    private readonly Action<ProjectSchedule>? revoke;
    private readonly Action<Guid>? openArtifact;
    private ProjectSchedule? edited;
    internal Guid ProjectId => projectId;
    private ProjectSchedule? Selected => (Schedules.SelectedItem as ScheduleRow)?.Schedule;

    public ProjectSchedulesView(Guid projectId, ProjectScheduleStore schedules, ProjectResearchStore research, Action registerRunner,
        Func<ProjectSchedule, bool> permit, Action<ProjectSchedule>? grant = null, Action<Guid>? openArtifact = null,
        Action<ProjectSchedule>? revoke = null)
    {
        this.projectId = projectId;
        this.schedules = schedules;
        this.research = research;
        this.registerRunner = registerRunner;
        this.permit = permit;
        this.grant = grant;
        this.openArtifact = openArtifact;
        this.revoke = revoke;
        InitializeComponent();
        Run(() => Refresh());
    }

    private void New_Click(object sender, RoutedEventArgs e) => Run(() => ShowEditor(null));
    private void Edit_Click(object sender, RoutedEventArgs e) => Run(() => ShowEditor(Selected));
    private void Refresh_Click(object sender, RoutedEventArgs e) => Run(() => Refresh());
    private void Repair_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        registerRunner();
        ScheduleStatus.Text = "Windows runner registered for this data folder.";
    });

    private void Save_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (!DateTime.TryParseExact(StartInput.Text.Trim(), LocalDateFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var start) || TimeZoneInfo.Local.IsInvalidTime(start) || start <= DateTime.Now)
            throw new ArgumentException("Enter a future local date and time as YYYY-MM-DD HH:MM.");
        var title = TitleInput.Text.Trim();
        if (title.Length == 0)
            throw new ArgumentException("Give this schedule a title.");
        var action = (ProjectScheduleAction)ActionInput.SelectedIndex;
        var cadence = (ProjectScheduleCadence)CadenceInput.SelectedIndex;
        Guid[] sources = action == ProjectScheduleAction.RefreshReport ? SourceOptions.Children.OfType<CheckBox>()
            .Where(option => option.IsChecked == true).Select(option => (Guid)option.Tag).ToArray() : [];
        if (action == ProjectScheduleAction.RefreshReport && sources.Length is < 1 or > ProjectScheduleStore.MaximumSources)
            throw new ArgumentException($"Choose 1–{ProjectScheduleStore.MaximumSources} project sources for the report.");
        var due = new DateTimeOffset(start, TimeZoneInfo.Local.GetUtcOffset(start));
        var message = MessageInput.Text.Trim();
        var schedule = edited is { } existing
            ? existing with { Title = title, Message = message, Action = action, Cadence = cadence, NextRun = due, SourceIds = sources }
            : ProjectSchedule.Create(projectId, title, action, cadence, due, sources, message);
        registerRunner();
        var hadGrant = permit(schedule);
        if (!hadGrant)
            grant?.Invoke(schedule);
        if (!permit(schedule))
            throw new InvalidOperationException("Settings → Permissions blocks this schedule. Review the current policy and grant.");
        ProjectSchedule saved;
        try { saved = schedules.Save(schedule); }
        catch
        {
            if (!hadGrant)
                revoke?.Invoke(schedule);
            throw;
        }
        var prior = edited;
        CloseEditor();
        Refresh(saved.Id);
        ScheduleStatus.Text = "Schedule approved and saved.";
        if (prior is not null && prior.PermissionResource != saved.PermissionResource)
            revoke?.Invoke(prior);
    });

    private void Pause_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (Selected is not { } schedule)
            return;
        schedules.SetPaused(projectId, schedule.Id, !schedule.Paused);
        Refresh(schedule.Id);
        ScheduleStatus.Text = schedule.Paused ? "Schedule resumed." : "Schedule paused.";
    });

    private void Delete_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (Selected is not { } schedule || MessagePrompt.Show(Window.GetWindow(this),
                $"Delete “{schedule.Title}” and its run history? Reports already saved in the project will remain available.",
                "Delete schedule", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        schedules.Delete(projectId, schedule.Id);
        if (edited?.Id == schedule.Id)
            CloseEditor();
        Refresh();
        ScheduleStatus.Text = "Schedule deleted.";
        revoke?.Invoke(schedule);
    });

    private void Cancel_Click(object sender, RoutedEventArgs e) => CloseEditor();
    private void Schedule_Selected(object sender, SelectionChangedEventArgs e) => Run(RefreshHistory);
    private void Run_Selected(object sender, SelectionChangedEventArgs e) => OpenReport.IsEnabled =
        openArtifact is not null && RunHistory.SelectedItem is RunRow { Run.ArtifactId: not null };

    private void OpenReport_Click(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (RunHistory.SelectedItem is RunRow { Run.ArtifactId: { } artifact })
            openArtifact?.Invoke(artifact);
    });

    private void Action_Selected(object sender, SelectionChangedEventArgs e)
    {
        var isReport = ActionInput.SelectedIndex == (int)ProjectScheduleAction.RefreshReport;
        SourceScope.Visibility = isReport ? Visibility.Visible : Visibility.Collapsed;
        MessageLabel.Text = isReport ? "Report notes (optional)" : "Reminder text (optional)";
    }

    private void ShowEditor(ProjectSchedule? schedule)
    {
        edited = schedule;
        EditorHeading.Text = edited is null ? "New schedule" : "Edit schedule";
        SourceOptions.Children.Clear();
        foreach (var source in research.ListSources(projectId))
        {
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = source.Name, TextWrapping = TextWrapping.Wrap }, Tag = source.Id,
                IsChecked = schedule?.SourceIds.Contains(source.Id) == true, Margin = new Thickness(0, 0, 0, 5)
            };
            choice.SetResourceReference(ForegroundProperty, "Text");
            SourceOptions.Children.Add(choice);
        }
        if (SourceOptions.Children.Count == 0)
            SourceOptions.Children.Add(new TextBlock { Text = "Add a document on the Sources tab to schedule a report.", TextWrapping = TextWrapping.Wrap });
        TitleInput.Text = schedule?.Title ?? "";
        MessageInput.Text = schedule?.Message ?? "";
        ActionInput.SelectedIndex = (int)(schedule?.Action ?? ProjectScheduleAction.Reminder);
        CadenceInput.SelectedIndex = (int)(schedule?.Cadence ?? ProjectScheduleCadence.Once);
        var due = schedule?.NextRun?.LocalDateTime;
        StartInput.Text = (due is { } next && next > DateTime.Now ? next : DateTime.Now.AddMinutes(5))
            .ToString(LocalDateFormat, CultureInfo.InvariantCulture);
        Editor.Visibility = Visibility.Visible;
        TitleInput.Focus();
    }

    private void CloseEditor()
    {
        edited = null;
        Editor.Visibility = Visibility.Collapsed;
    }

    private void Refresh(Guid? preferred = null)
    {
        var selection = preferred ?? Selected?.Id;
        var rows = schedules.List(projectId).Select(schedule => new ScheduleRow(schedule, Describe(schedule))).ToArray();
        Schedules.ItemsSource = rows;
        Schedules.SelectedItem = rows.FirstOrDefault(row => row.Schedule.Id == selection) ?? rows.FirstOrDefault();
        ScheduleStatus.Text = rows.Length == 0 ? "No reminders or report refreshes have been scheduled." : "";
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        var schedule = Selected;
        EditSchedule.IsEnabled = DeleteSchedule.IsEnabled = schedule is not null;
        PauseSchedule.IsEnabled = schedule?.NextRun is not null;
        PauseSchedule.Content = schedule?.Paused == true ? "Resume" : "Pause";
        var rows = schedule is null ? [] : schedules.ListHistory(projectId, schedule.Id)
            .Select(run => new RunRow(run, $"{run.Status} · {run.Due.ToLocalTime():g}")).ToArray();
        RunHistory.ItemsSource = rows;
        RunHistory.SelectedItem = rows.FirstOrDefault();
        RunHistory.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryPlaceholder.Text = schedule is null ? "Select a schedule to see its history." : rows.Length == 0 ? "No recorded runs." : "";
        OpenReport.IsEnabled = openArtifact is not null && rows.FirstOrDefault()?.Run.ArtifactId is not null;
    }

    private static string Describe(ProjectSchedule schedule)
    {
        var action = schedule.Action == ProjectScheduleAction.Reminder ? "Reminder" : $"Source digest · {schedule.SourceIds.Count} sources";
        var next = schedule.NextRun is { } due ? $"{(schedule.Paused ? "Paused" : "Next run")} · {due.ToLocalTime():g}" : "Finished";
        return $"{action} · {next}";
    }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or SqliteException)
        {
            ScheduleStatus.Text = error is SqliteException ? "The project database could not complete this action. Refresh and try again." : error.Message;
        }
    }

    private sealed record ScheduleRow(ProjectSchedule Schedule, string Detail);
    private sealed record RunRow(ProjectScheduleRun Run, string Detail);
}
