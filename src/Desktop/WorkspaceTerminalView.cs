using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Arcanum.Desktop;

internal sealed class WorkspaceTerminalView : UserControl, IDisposable
{
    private const int OutputLimit = 60000;
    private readonly TextBox output;
    private readonly TextBox input;
    private readonly Button send;
    private readonly TextBlock status;
    private readonly string folder;
    private readonly bool commandPrompt;
    private Process? process;

    public WorkspaceTerminalView(string folder, bool commandPrompt)
    {
        this.folder = folder;
        this.commandPrompt = commandPrompt;
        var panel = new DockPanel { Margin = new Thickness(9) };
        status = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(status, Dock.Top);
        panel.Children.Add(status);
        var commandBar = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = true };
        DockPanel.SetDock(commandBar, Dock.Bottom);
        send = new Button { Name = "RunTerminalCommand", Content = "Run", Margin = new Thickness(6, 0, 0, 0) };
        send.Click += async (_, _) => await SendAsync();
        DockPanel.SetDock(send, Dock.Right);
        commandBar.Children.Add(send);
        input = new TextBox { Name = "TerminalInput", FontFamily = new FontFamily("Consolas"), Padding = new Thickness(7) };
        System.Windows.Automation.AutomationProperties.SetName(input, "Terminal command");
        input.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SendAsync();
            }
        };
        commandBar.Children.Add(input);
        panel.Children.Add(commandBar);
        output = new TextBox
        {
            Name = "TerminalOutput", IsReadOnly = true, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(7)
        };
        System.Windows.Automation.AutomationProperties.SetName(output, "Terminal output");
        panel.Children.Add(output);
        Content = panel;
    }

    public void Start()
    {
        try
        {
            var executable = commandPrompt ? "cmd.exe" : @"WindowsPowerShell\v1.0\powershell.exe";
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, executable))
            {
                WorkingDirectory = Directory.CreateDirectory(folder).FullName,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in commandPrompt ? new[] { "/d", "/q" } : new[] { "-NoLogo", "-Command", "-" })
                start.ArgumentList.Add(arg);
            var shell = new Process { StartInfo = start, EnableRaisingEvents = true };
            process = shell;
            shell.OutputDataReceived += (_, e) => PostLine(shell, e.Data);
            shell.ErrorDataReceived += (_, e) => PostLine(shell, e.Data);
            shell.Exited += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                if (process == shell)
                    SetClosed("Shell exited. Open a new terminal tab for another session.");
            });
            if (!shell.Start())
                throw new InvalidOperationException("Windows did not start the terminal.");
            shell.BeginOutputReadLine();
            shell.BeginErrorReadLine();
            status.Text = $"{(commandPrompt ? "Command Prompt" : "PowerShell")} · {folder}";
            status.ToolTip = folder;
            input.Focus();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            Dispose();
            SetClosed("The shell or its working folder could not be opened.");
        }
    }

    private async Task SendAsync()
    {
        if (process is not { } shell || shell.HasExited || string.IsNullOrWhiteSpace(input.Text))
            return;
        var command = input.Text;
        input.Clear();
        AppendLine($"> {command}");
        try
        {
            await shell.StandardInput.WriteLineAsync(command);
            await shell.StandardInput.FlushAsync();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            SetClosed("The shell is no longer accepting commands.");
        }
    }

    private void PostLine(Process shell, string? text)
    {
        if (text is not null)
            Dispatcher.BeginInvoke(() =>
            {
                if (process == shell)
                    AppendLine(text);
            });
    }

    private void AppendLine(string text)
    {
        output.AppendText(text + Environment.NewLine);
        if (output.Text.Length > OutputLimit)
            output.Text = output.Text[^OutputLimit..];
        output.ScrollToEnd();
    }

    private void SetClosed(string message)
    {
        status.Text = message;
        input.IsEnabled = send.IsEnabled = false;
    }

    public void Dispose()
    {
        if (process is not { } shell)
            return;
        process = null;
        try
        {
            if (!shell.HasExited)
                shell.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        finally { shell.Dispose(); }
    }
}
