using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.Desktop;
using Arcanum.LocalServices;

internal static class TeamWorkspaceDesktopChecks
{
    public static Task RunAsync(string runtime, string model, string scratch)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var app = new App(startDesktop: false);
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await ExerciseAsync(runtime, model, scratch);
                    completion.TrySetResult();
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
                finally
                {
                    app.Dispatcher.InvokeShutdown();
                }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromMinutes(3));
    }

    private static async Task ExerciseAsync(string runtime, string model, string scratch)
    {
        var data = Directory.CreateDirectory(Path.Combine(scratch, $"team-desktop-{Guid.NewGuid():N}")).FullName;
        var preferences = Path.Combine(data, "preferences.json");
        File.WriteAllText(preferences, JsonSerializer.Serialize(new { Models = new[] { model }, Backend = (int)ComputeBackend.Cpu }));
        var chats = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3"));
        var project = chats.CreateProject(new ProjectDetails("Team fixture"));
        var store = new TeamWorkspaceStore(data);
        var state = store.Open(project.Id, project.Name);
        var role = new TeamRole(Guid.NewGuid(), "Developer", model, "For a greeting, reply briefly in message using action finish.", false, false);
        state.Roles.Add(role);
        state.SupervisorId = role.Id;
        store.Save(state);

        var window = new MainWindow(chats, runtime, preferences, 0, _ => model)
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        window.Show();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        try
        {
            Click((Button)window.FindName("WorkspaceToggleButton"));
            var pages = (Grid)window.FindName("WorkspacePages");
            var launcher = pages.Children.OfType<WorkspaceStartView>().Single();
            Click((Button)launcher.FindName("TeamWorkspaceButton"));
            var projectMenu = (ContextMenu)typeof(MainWindow)
                .GetField("historyMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var item = projectMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, project.Name));
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            var team = pages.Children.OfType<TeamWorkspaceView>().Single();
            if (!team.IsVisible || ((FrameworkElement)window.FindName("ComposerSurface")).IsVisible)
                throw new InvalidOperationException("The launcher did not open the team in full view.");

            var input = (TextBox)team.FindName("TeamComposer");
            var status = (TextBlock)team.FindName("StatusText");
            var stop = (Button)team.FindName("StopButton");
            input.Text = "Say hello to the team. This is a chat message and no files or checks are needed.";
            Click((Button)team.FindName("SendButton"));
            if (stop.Visibility != Visibility.Visible)
                throw new InvalidOperationException($"The team run did not expose its stop control. {status.Text}");
            await WaitUntilAsync(() => stop.Visibility == Visibility.Collapsed, () => status.Text);

            var restored = store.Open(project.Id, project.Name);
            if (restored.Tasks is not [{ Status: "Completed" }] ||
                !restored.Activity.Any(entry => entry.Author == role.Name && entry.Kind == "Message" && entry.Text.Length > 0))
                throw new InvalidOperationException($"The live local model did not complete the team request. {status.Text} " +
                    string.Join(" | ", restored.Activity.Select(entry => entry.Text)));
            Console.WriteLine("Workspace launcher, full-view UI, real CPU model response and saved team activity passed.");

            var delete = (Button)team.FindName("DeleteProjectButton");
            ((Expander)team.FindName("FolderControls")).IsExpanded = true;
            void RespondToDeletion(string response)
            {
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var dialog = Application.Current.Windows.OfType<DeleteConfirmationDialog>().Single();
                    Click((Button)dialog.FindName(response));
                }));
                Click(delete);
            }

            RespondToDeletion("CancelButton");
            if (chats.GetProject(project.Id) is null || !Directory.Exists(state.Folder))
                throw new InvalidOperationException("Cancel should preserve the project and folder.");
            RespondToDeletion("DeleteButton");
            if (chats.GetProject(project.Id) is not null || Directory.Exists(state.Folder) ||
                pages.Children.OfType<TeamWorkspaceView>().Any())
                throw new InvalidOperationException("Confirmed deletion should remove the project, recycle its folder, and close the team tab.");
            Console.WriteLine("Project deletion dialog cancellation and confirmed recycling passed.");
        }
        finally
        {
            window.Close();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static async Task WaitUntilAsync(Func<bool> predicate, Func<string> status)
    {
        var timeout = DateTime.UtcNow.AddMinutes(2);
        while (!predicate() && DateTime.UtcNow < timeout)
            await Task.Delay(50);
        if (!predicate())
            throw new TimeoutException(status());
    }
}
