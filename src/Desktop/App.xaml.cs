using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class App : Application
{
    private readonly bool startDesktop;
    private Mutex? dataLock;
    private bool ownsDataLock;

    public App() : this(startDesktop: true) { }

    internal App(bool startDesktop) => this.startDesktop = startDesktop;

    internal void ApplyPalette(bool light)
    {
        var dictionaries = Resources.MergedDictionaries;
        var palette = dictionaries[^1];
        var source = light ? "PaletteLight.xaml" : "PaletteDark.xaml";
        if (!palette.Source.OriginalString.EndsWith(source, StringComparison.Ordinal))
            dictionaries[^1] = new ResourceDictionary { Source = new Uri($"/Arcanum;component/{source}", UriKind.Relative) };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!startDesktop)
            return;
        if (e.Args is [VisionWindowCapture.HelperOption, var handle, var processId])
        {
            Shutdown(VisionWindowCapture.RunHelper(handle, processId));
            return;
        }

        if (e.Args is [AppUpdateInstaller.ApplyOption, var plan])
        {
            Shutdown(await Task.Run(() => AppUpdateInstaller.ApplyAndRestart(plan)));
            return;
        }

        try
        {
            var overrideData = ReadOption(e.Args, "--data-dir");
            var data = Path.GetFullPath(overrideData ?? DefaultDataDirectory);
            if (e.Args.Contains("--run-project-schedules", StringComparer.Ordinal))
            {
                await RunProjectSchedulesAsync(data);
                Shutdown(0);
                return;
            }
            var runtime = Path.GetFullPath(ReadOption(e.Args, "--runtime-dir") ?? BundledRuntimeDirectory);
            dataLock = CreateDataMutex(data, "Arcanum");
            try { ownsDataLock = dataLock.WaitOne(0); }
            catch (AbandonedMutexException) { ownsDataLock = true; }
            if (!ownsDataLock)
            {
                MessagePrompt.Show(null, "Arcanum is already open for this data folder.", "Arcanum",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown(1);
                return;
            }

            if (overrideData is null)
                await Task.Run(() => ImportLegacyProfile(data));

            string? previousData = null;
            string? restoreError = null;
            try
            {
                previousData = await Task.Run(() => ArcanumDataBackup.ApplyPending(data));
            }
            catch (Exception error) when (File.Exists(Path.Combine(data, "chats.sqlite3")) &&
                                           error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
            {
                restoreError = $"Arcanum is using your existing data. The backup is still staged and can be retried by reopening Arcanum.\n\n{error.Message}";
            }
            var store = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3"));
            var recovered = store.RecoverInterruptedReplies();
            MainWindow = new MainWindow(store, runtime, Path.Combine(data, "preferences.json"), recovered);
            MainWindow.Show();
            if (ReadOption(e.Args, AppUpdateInstaller.CleanupOption) is { } updateDirectory)
                _ = AppUpdateInstaller.CleanupAsync(data, updateDirectory);
            if (ReadOption(e.Args, AppUpdateInstaller.ErrorOption) is { } updateError)
                MessagePrompt.Show(MainWindow, updateError, "Arcanum update", image: MessageBoxImage.Warning);
            if (previousData is not null)
            {
                var message = previousData.Length > 0
                    ? $"Your backup was restored. Your previous data is available at:\n\n{previousData}"
                    : "Your backup was restored.";
                MessagePrompt.Show(MainWindow, message, "Data restored", image: MessageBoxImage.Information);
            }
            else if (restoreError is not null)
            {
                MessagePrompt.Show(MainWindow, restoreError, "Restore could not finish", image: MessageBoxImage.Warning);
            }
        }
        catch (Exception error)
        {
            if (e.Args.Contains("--run-project-schedules", StringComparer.Ordinal))
                System.Diagnostics.Trace.TraceError("Arcanum schedule runner failed: {0}", error.GetType().Name);
            else
                MessagePrompt.Show(null, error.Message, "Arcanum could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    internal static string InstallDirectory
    {
        get
        {
            var appDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            var parent = Path.GetDirectoryName(appDirectory);
            if (parent is not null && Path.GetFileName(appDirectory).Equals("app", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Environment.ProcessPath, Path.Combine(parent, "Arcanum.exe"), StringComparison.OrdinalIgnoreCase))
                return parent;
            return appDirectory;
        }
    }

    internal static string BundledRuntimeDirectory => Path.Combine(InstallDirectory, "runtime");

    internal static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".arcanum");

    private static Mutex CreateDataMutex(string data, string applicationName) =>
        new(false, $"Local\\{applicationName}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToUpperInvariant())))}");

    private static void ImportLegacyProfile(string data)
    {
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalChat");
        if (Directory.Exists(data) || !File.Exists(Path.Combine(legacy, "chats.sqlite3")))
            return;

        using var legacyLock = CreateDataMutex(legacy, "LocalChat");
        bool acquired;
        try { acquired = legacyLock.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
            throw new IOException("Close LocalChat before opening Arcanum for the first time so its profile can be copied.");
        try { ArcanumDataBackup.CopyLegacyProfile(legacy, data); }
        finally { legacyLock.ReleaseMutex(); }
    }

    private static async Task RunProjectSchedulesAsync(string data)
    {
        var database = Path.Combine(data, "chats.sqlite3");
        if (!File.Exists(database))
            return;
        using var maintenance = ArcanumDataBackup.LockMaintenance(data);
        var store = new SqliteConversationStore(database);
        var research = new ProjectResearchStore(store, data);
        var permissions = new ProjectPermissionStore(data);
        var results = ProjectScheduleRunner.RunDue(new ProjectScheduleStore(store, research),
            schedule => permissions.Allows(schedule.ProjectId, ProjectCapability.Schedule, schedule.PermissionResource));
        if (results.Count > 0)
            await ProjectScheduleDesktopNotifications.ShowAsync(results.Where(run =>
                run.Action != ProjectScheduleAction.Reminder || run.Status != ProjectScheduleStatus.Completed ||
                run.PermissionResource is { } scope &&
                    permissions.Allows(run.ProjectId, ProjectCapability.Schedule, scope)).ToArray());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (ownsDataLock)
            dataLock!.ReleaseMutex();
        dataLock?.Dispose();
        base.OnExit(e);
    }

    private static string? ReadOption(string[] arguments, string option)
    {
        var index = Array.IndexOf(arguments, option);
        if (index < 0)
            return null;
        if (index + 1 >= arguments.Length || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException($"Provide a folder after {option}.");
        return arguments[index + 1];
    }
}
