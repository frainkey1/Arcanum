using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class ConvertMediaView : UserControl
{
    private readonly Func<LocalMediaFiles> files;
    private string? source;
    private FileConversions? plan;
    private CancellationTokenSource? job;
    private Task operation = Task.CompletedTask;

    internal ConvertMediaView(Func<LocalMediaFiles> files)
    {
        this.files = files;
        InitializeComponent();
    }

    internal bool CancelJob()
    {
        if (job is null)
            return false;
        job.Cancel();
        return true;
    }

    internal Task StopAsync()
    {
        CancelJob();
        return operation;
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Choose a file to convert", Filter = "All files|*.*|" + LocalMediaFiles.FileFilter + "|" + LocalMediaFiles.ImageFilter };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await OpenAsync(dialog.FileName);
    }

    private void File_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = job is null && DropPath(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void File_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (job is null && DropPath(e) is { } path)
            await OpenAsync(path);
    }

    private static string? DropPath(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths ? paths[0] : null;

    internal Task OpenAsync(string path) => RunAsync("Inspecting file…", async token =>
    {
        var detected = await FileConversions.InspectAsync(path, files, token);
        var targets = detected.Options;
        source = path;
        plan = detected;
        FileName.Text = Path.GetFileName(path);
        FileName.ToolTip = path;
        Formats.ItemsSource = targets;
        Formats.SelectedIndex = targets.Count > 1 && targets[0].Extension == ".zip" ? 1 : 0;
        return targets.Count == 0 ? "No compatible output formats are available for this file." : "";
    });

    private void Format_Changed(object sender, SelectionChangedEventArgs e)
    {
        UpdateControls();
        FormatNote.Text = (Formats.SelectedItem as FileConversionOption)?.Description ?? "";
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (source is not { } file || plan is not { } selected || Formats.SelectedItem is not FileConversionOption target)
            return;
        var name = Path.GetFileNameWithoutExtension(file);
        string output;
        if (target.Folder)
        {
            var location = new OpenFolderDialog { Title = $"Choose a parent folder for “{name} - extracted”" };
            if (location.ShowDialog(Window.GetWindow(this)) != true)
                return;
            output = Path.Combine(location.FolderName, name + " - extracted");
        }
        else
        {
            var dialog = new SaveFileDialog
            {
                Title = "Save converted file", FileName = name, DefaultExt = target.Extension,
                Filter = $"{target.Label} (*{target.Extension})|*{target.Extension}"
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;
            output = dialog.FileName;
        }
        await RunAsync("Converting file…", async token =>
        {
            var progress = new Progress<GenerationProgress>(update =>
            {
                if (job?.Token != token || token.IsCancellationRequested)
                    return;
                Status.Text = update.ToString();
                ConvertJobProgress.IsIndeterminate = update.Percentage is null;
                ConvertJobProgress.Value = update.Percentage ?? 0;
            });
            await selected.ConvertAsync(target, output, token, progress);
            return $"Saved {Path.GetFileName(output)}.";
        });
    }

    private Task RunAsync(string status, Func<CancellationToken, Task<string>> action)
    {
        if (job is not null)
            return operation;
        var stop = new CancellationTokenSource();
        job = stop;
        Status.Text = status;
        ConvertJobProgress.Value = 0;
        ConvertJobProgress.IsIndeterminate = true;
        ConvertJobProgress.Visibility = Visibility.Visible;
        UpdateControls();
        operation = ExecuteAsync();
        return operation;

        async Task ExecuteAsync()
        {
            await Task.Yield();
            try { Status.Text = await action(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { Status.Text = "Stopped."; }
            catch (Exception error) when (ProjectResearchView.IsProjectError(error) ||
                error is TimeoutException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException or System.Text.DecoderFallbackException)
            {
                Status.Text = error.Message;
            }
            finally
            {
                job = null;
                ConvertJobProgress.Visibility = Visibility.Collapsed;
                stop.Dispose();
                UpdateControls();
            }
        }
    }

    private void UpdateControls()
    {
        var idle = job is null;
        OpenButton.IsEnabled = idle;
        Formats.IsEnabled = idle && Formats.Items.Count > 0;
        ConvertButton.IsEnabled = idle && Formats.SelectedIndex >= 0;
        StopButton.IsEnabled = !idle;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelJob();
}

