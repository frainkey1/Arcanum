using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class ProjectToolsView : UserControl
{
    private readonly ProjectToolQueue queue;
    private readonly ProjectPermissionStore permissions;
    private readonly Func<ProjectToolKind, string, string, string, Task<ProjectToolProposal>> propose;
    private readonly Func<ProjectToolProposal, bool, CancellationToken, Task> run;
    private readonly Func<ProjectToolProposal, CancellationToken, Task> approveConversation;
    private readonly Func<ProjectToolProposal, CancellationToken, Task<bool>> tryRunWithoutPrompt;
    private readonly Action<ProjectToolProposal> deny;
    private readonly Func<CancellationToken, Task<string>> discover;
    private readonly Action<Button> pluginAccess;
    private CancellationTokenSource? operation;

    internal ProjectToolsView(Guid projectId, string projectName, ProjectToolQueue queue, ProjectPermissionStore permissions,
        Func<ProjectToolKind, string, string, string, Task<ProjectToolProposal>> propose,
        Func<ProjectToolProposal, bool, CancellationToken, Task> run,
        Func<ProjectToolProposal, CancellationToken, Task> approveConversation,
        Func<ProjectToolProposal, CancellationToken, Task<bool>> tryRunWithoutPrompt, Action<ProjectToolProposal> deny,
        Func<CancellationToken, Task<string>> discover, Action<Button> pluginAccess)
    {
        ProjectId = projectId;
        this.queue = queue;
        this.permissions = permissions;
        this.propose = propose;
        this.run = run;
        this.approveConversation = approveConversation;
        this.tryRunWithoutPrompt = tryRunWithoutPrompt;
        this.deny = deny;
        this.discover = discover;
        this.pluginAccess = pluginAccess;
        InitializeComponent();
        Heading.Text = $"Tools · {projectName}";
        Kinds.ItemsSource = new Choice[]
        {
            new(ProjectToolKind.List, "List files", "List the contents of the current project folder."),
            new(ProjectToolKind.Read, "Read file", "Enter a project-relative path, or an absolute local path with Full access."),
            new(ProjectToolKind.Search, "Find files", "Enter part of a filename to find in the project."),
            new(ProjectToolKind.Edit, "Stage a text edit", "Enter the relative path, the exact existing text, and its replacement. The existing text must occur once."),
            new(ProjectToolKind.GitStatus, "Git status", "Review status for the current project folder."),
            new(ProjectToolKind.GitDiff, "Git diff", "Review unstaged changes in the current project folder."),
            new(ProjectToolKind.Command, "Run command", "Choose an executable. Full access runs it in the project folder with your Windows account."),
            new(ProjectToolKind.Plugin, "Call a local plugin", "Discover an enabled plugin tool, then enter the plugin ID, tool name and JSON arguments."),
            new(ProjectToolKind.Create, "Stage a new file", "Enter a relative path and the full contents. Existing files are protected.")
        };
        Kinds.SelectedIndex = 0;
        Refresh();
    }

    internal Guid ProjectId { get; }
    internal bool IsBusy => operation is not null;
    internal void Cancel() => operation?.Cancel();

    internal void Refresh(Guid? selected = null)
    {
        var id = selected ?? Current?.Id;
        var rows = queue.List(ProjectId).Select(proposal => new Row(proposal)).ToArray();
        Proposals.ItemsSource = rows;
        Proposals.SelectedItem = rows.FirstOrDefault(row => row.Proposal.Id == id) ?? rows.FirstOrDefault();
        UpdateActions();
    }

    private ProjectToolProposal? Current => (Proposals.SelectedItem as Row)?.Proposal;

    private void Kind_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Kinds.SelectedItem is not Choice choice || TargetLabel is null)
            return;
        Explanation.Text = choice.Description;
        var hasTarget = choice.Kind is ProjectToolKind.Read or ProjectToolKind.Search or ProjectToolKind.Edit or
            ProjectToolKind.Command or ProjectToolKind.Plugin or ProjectToolKind.Create;
        var hasExpected = choice.Kind is ProjectToolKind.Edit or ProjectToolKind.Plugin;
        var hasInput = hasExpected || choice.Kind is ProjectToolKind.Command or ProjectToolKind.Create;
        TargetLabel.Visibility = TargetInput.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
        ExpectedLabel.Visibility = ExpectedInput.Visibility = hasExpected ? Visibility.Visible : Visibility.Collapsed;
        InputLabel.Visibility = ProposalInput.Visibility = hasInput ? Visibility.Visible : Visibility.Collapsed;
        ExecutableButton.Visibility = choice.Kind == ProjectToolKind.Command ? Visibility.Visible : Visibility.Collapsed;
        DiscoveryButton.Visibility = PluginAccessButton.Visibility =
            choice.Kind == ProjectToolKind.Plugin ? Visibility.Visible : Visibility.Collapsed;
        TargetLabel.Text = choice.Kind switch
        {
            ProjectToolKind.Command => "Executable path",
            ProjectToolKind.Plugin => "Plugin ID",
            ProjectToolKind.Search => "Search text",
            _ => "File path"
        };
        ExpectedLabel.Text = choice.Kind == ProjectToolKind.Plugin ? "Tool name" : "Exact original text";
        InputLabel.Text = choice.Kind switch
        {
            ProjectToolKind.Command => "Arguments, one per line",
            ProjectToolKind.Plugin => "JSON arguments",
            ProjectToolKind.Create => "New file contents",
            _ => "Replacement text"
        };
        TargetInput.Clear();
        ExpectedInput.Clear();
        ProposalInput.Clear();
    }

    private void Executable_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Windows executables|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            TargetInput.Text = dialog.FileName;
    }

    private void PluginAccess_Click(object sender, RoutedEventArgs e) => pluginAccess(PluginAccessButton);

    private async void Discover_Click(object sender, RoutedEventArgs e) => await OperateAsync(async token =>
    {
        Details.Text = await discover(token);
    });

    private async void Queue_Click(object sender, RoutedEventArgs e) => await OperateAsync(async token =>
    {
        if (Kinds.SelectedItem is not Choice choice)
            return;
        var item = await propose(choice.Kind, TargetInput.Text.Trim(), ExpectedInput.Text, ProposalInput.Text);
        var ran = await tryRunWithoutPrompt(item, token);
        Refresh(item.Id);
        Status.Text = ran ? Current?.Status.ToString() : "Proposal queued for review.";
    });

    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Details is null)
            return;
        Details.Text = Current is { } item ? Format(item) : "";
        UpdateActions();
    }

    internal static string Format(ProjectToolProposal item)
    {
        var output = !string.IsNullOrEmpty(item.Result) ? $"\n\n{item.Result}" : "";
        var input = item.Kind switch
        {
            ProjectToolKind.Edit => $"\n\nOriginal\n− {item.Expected}\n\nReplacement\n+ {item.Input}",
            ProjectToolKind.Create => $"\n\nNew file\n{item.Input}",
            ProjectToolKind.Plugin => $"\n\n{item.Input}",
            ProjectToolKind.Command => $"\n\nArguments\n{item.Input}",
            _ => ""
        };
        var status = item is { TeamRunId: not null, Status: ProjectToolStatus.Pending }
            ? "Review in Team Workspace"
            : item.Status.ToString();
        var mode = item.FullAccess ? " · Full access" : "";
        return $"{item.Kind} · {status}{mode}\n{item.Folder}\n{item.Target}{input}{output}";
    }

    private void UpdateActions()
    {
        if (ApproveConversation is null)
            return;
        var pending = Current is { Status: ProjectToolStatus.Pending, TeamRunId: null } && operation is null;
        DenyButton.IsEnabled = pending;
        var canApprove = pending && Current?.FullAccess == false;
        ApproveOnce.IsEnabled = ApproveProject.IsEnabled = canApprove;
        ApproveConversation.Visibility = Current?.ChatId is not null ? Visibility.Visible : Visibility.Collapsed;
        ApproveConversation.IsEnabled = canApprove;
        UseProjectGrant.IsEnabled = canApprove && Current is { } item && permissions.Allows(ProjectId, item.Capability, item.Resource);
        ReverseButton.IsEnabled = operation is null && Current is { Status: ProjectToolStatus.Completed, Kind: ProjectToolKind.Edit, Input.Length: > 0 };
        StopButton.Visibility = operation is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Once_Click(object sender, RoutedEventArgs e) => await ApproveAsync(once: true, grant: false);
    private async void Conversation_Click(object sender, RoutedEventArgs e) => await OperateAsync(async token =>
    {
        if (Current is not { Status: ProjectToolStatus.Pending, ChatId: not null, FullAccess: false } proposal)
            return;
        await approveConversation(proposal, token);
        Refresh(proposal.Id);
        Status.Text = Current?.Status.ToString();
    });
    private async void Grant_Click(object sender, RoutedEventArgs e) => await ApproveAsync(once: false, grant: true);
    private async void ExistingGrant_Click(object sender, RoutedEventArgs e) => await ApproveAsync(once: false, grant: false);
    private void Stop_Click(object sender, RoutedEventArgs e) => operation?.Cancel();

    private async Task ApproveAsync(bool once, bool grant)
    {
        if (Current is not { Status: ProjectToolStatus.Pending, TeamRunId: null, FullAccess: false } proposal)
            return;
        await OperateAsync(async token =>
        {
            if (grant)
                permissions.Grant(ProjectId, proposal.Capability, proposal.Resource);
            await run(proposal, once, token);
            Refresh(proposal.Id);
            Status.Text = Current?.Status.ToString();
        });
    }

    private async void Reverse_Click(object sender, RoutedEventArgs e) => await OperateAsync(async token =>
    {
        if (Current is not { Status: ProjectToolStatus.Completed, Kind: ProjectToolKind.Edit } original)
            return;
        var reversal = await propose(ProjectToolKind.Edit, original.Target, original.Input, original.Expected);
        var ran = reversal.FullAccess && await tryRunWithoutPrompt(reversal, token);
        Refresh(reversal.Id);
        Status.Text = ran ? Current?.Status.ToString() : "Reverse edit queued for review.";
    });

    private async void Deny_Click(object sender, RoutedEventArgs e) => await OperateAsync(_ =>
    {
        if (Current is { Status: ProjectToolStatus.Pending, TeamRunId: null } item)
        {
            deny(item);
            Refresh(item.Id);
            Status.Text = "Proposal denied.";
        }
        return Task.CompletedTask;
    });

    private async Task OperateAsync(Func<CancellationToken, Task> action)
    {
        if (operation is not null)
            return;
        using var source = new CancellationTokenSource();
        operation = source;
        Status.Text = "";
        UpdateActions();
        try { await action(source.Token); }
        catch (OperationCanceledException) { Status.Text = "Stopped."; }
        catch (Exception error) { Status.Text = error.Message; }
        finally
        {
            operation = null;
            UpdateActions();
        }
    }

    private sealed record Choice(ProjectToolKind Kind, string Name, string Description);
    private sealed record Row(ProjectToolProposal Proposal)
    {
        public string Label => $"{Proposal.Status} · {Proposal.Kind} {Proposal.Target}";
    }
}
