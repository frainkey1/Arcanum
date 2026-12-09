using System.IO;
using System.Windows;
using System.Windows.Controls;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class GgufMediaView : UserControl
{
    private readonly string quantizer;
    private readonly Func<CancellationToken, Task<IDisposable>> reserveRuntime;
    private LocalModelFile? model;
    private LocalModelFile? blob;
    private CancellationTokenSource? job;
    private Task operation = Task.CompletedTask;

    internal GgufMediaView(string quantizer, Func<CancellationToken, Task<IDisposable>> reserveRuntime)
    {
        this.quantizer = quantizer;
        this.reserveRuntime = reserveRuntime;
        InitializeComponent();
        Formats.ItemsSource = GgufMediaTools.OutputFormats;
        Formats.SelectedIndex = 0;
        RefreshControls();
    }

    private async void ChooseModel_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Choose a GGUF model", Filter = "GGUF models (*.gguf)|*.gguf" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await OpenAsync(picker.FileName, isBlob: false);
    }

    private async void ChooseBlob_Click(object sender, RoutedEventArgs e)
    {
        var modelDirectory = Environment.GetEnvironmentVariable("OLLAMA_MODELS");
        if (string.IsNullOrWhiteSpace(modelDirectory))
            modelDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ollama", "models");
        var blobs = Path.Combine(modelDirectory, "blobs");
        var picker = new OpenFileDialog { Title = "Choose an Ollama blob", Filter = "All files|*.*",
            InitialDirectory = Directory.Exists(blobs) ? blobs : "" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await OpenAsync(picker.FileName, isBlob: true);
    }

    private void File_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = job is null && DropFile(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void File_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (job is null && DropFile(e) is { } path)
            await OpenAsync(path, isBlob: sender is FrameworkElement { Tag: "Blob" });
    }

    private static string? DropFile(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths && File.Exists(paths[0]) ? paths[0] : null;

    internal Task OpenAsync(string path, bool isBlob) => RunAsync("Inspecting GGUF…", async token =>
    {
        var display = isBlob ? BlobName : ModelName;
        if (isBlob)
            blob = null;
        else
        {
            model = null;
            AllowRequantize.IsChecked = false;
        }
        display.Text = Path.GetFileName(path);
        display.ToolTip = path;
        var result = await Task.Run(() => isBlob ? GgufMediaTools.InspectBlob(path, token)
            : ModelLibrary.Inspect(path, token), token);
        token.ThrowIfCancellationRequested();
        if (result.State != LocalModelState.Available)
            return result.StatusDetail;

        var precision = string.IsNullOrWhiteSpace(result.Quantization) ? "" : $" · {result.Quantization}";
        display.Text = result.Name + precision;
        if (isBlob)
            blob = result;
        else
            model = result;
        return "";
    });

    private async void SaveModel_Click(object sender, RoutedEventArgs e)
    {
        if (model is not { } source || Formats.SelectedItem is not string format ||
            PickDestination($"{SafeName(Path.GetFileNameWithoutExtension(source.Path))}-{format}") is not { } path)
            return;
        var allow = AllowRequantize.IsChecked == true;
        await RunAsync("Preparing GGUF conversion…", async token =>
        {
            using var reservation = await reserveRuntime(token);
            var progress = new Progress<GenerationProgress>(update =>
            {
                if (job?.Token != token || token.IsCancellationRequested)
                    return;
                Status.Text = update.ToString();
                JobProgress.IsIndeterminate = update.Percentage is null;
                JobProgress.Value = update.Percentage ?? 0;
            });
            await GgufMediaTools.ChangePrecisionAsync(quantizer, source.Path, path, format, allow, token, progress);
            return $"Saved {Path.GetFileName(path)}.";
        });
    }

    private async void SaveBlob_Click(object sender, RoutedEventArgs e)
    {
        if (blob is not { } source)
            return;
        var name = SafeName(source.Name);
        var precision = source.Quantization;
        if (precision.Length > 0 && !name.EndsWith(precision, StringComparison.OrdinalIgnoreCase))
            name += "-" + precision;
        if (PickDestination(name) is not { } path)
            return;
        await RunAsync("Exporting GGUF…", async token =>
        {
            await GgufMediaTools.ExportBlobAsync(source.Path, path, token);
            return $"Saved {Path.GetFileName(path)}.";
        });
    }

    private string? PickDestination(string name)
    {
        var picker = new SaveFileDialog { Title = "Save new GGUF", Filter = "GGUF model (*.gguf)|*.gguf",
            FileName = name, DefaultExt = ".gguf", OverwritePrompt = false };
        return picker.ShowDialog(Window.GetWindow(this)) == true ? picker.FileName : null;
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Take(112).Select(character => invalid.Contains(character) ? '-' : character).ToArray())
            .Trim(' ', '.', '-');
        if (clean.StartsWith("sha256-", StringComparison.OrdinalIgnoreCase))
            return "Ollama model " + clean[7..Math.Min(clean.Length, 19)];
        return clean.Length == 0 ? "Model" : clean;
    }

    private Task RunAsync(string status, Func<CancellationToken, Task<string>> action)
    {
        if (job is not null)
            return operation;
        var stop = new CancellationTokenSource();
        job = stop;
        Status.Text = status;
        JobProgress.Value = 0;
        JobProgress.IsIndeterminate = true;
        JobProgress.Visibility = Visibility.Visible;
        RefreshControls();
        operation = ExecuteAsync();
        return operation;

        async Task ExecuteAsync()
        {
            await Task.Yield();
            try { Status.Text = await action(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { Status.Text = "Stopped."; }
            catch (Exception error) when (ProjectResearchView.IsProjectError(error) ||
                error is System.ComponentModel.Win32Exception or TimeoutException or NotSupportedException)
            {
                Status.Text = error.Message;
            }
            finally
            {
                job = null;
                JobProgress.Visibility = Visibility.Collapsed;
                stop.Dispose();
                RefreshControls();
            }
        }
    }

    private void RefreshControls()
    {
        var idle = job is null;
        var format = Formats.SelectedItem as string;
        var floatOutput = format is not null && GgufMediaTools.IsFloatingPoint(format);
        var requantizing = model is not null && !GgufMediaTools.IsFloatingPoint(model.Quantization) && !floatOutput;
        ChooseModel.IsEnabled = ChooseBlob.IsEnabled = Formats.IsEnabled = idle;
        SaveModel.Content = floatOutput ? "Save at this precision…" : "Quantize…";
        SaveModel.IsEnabled = idle && model is not null && format is not null &&
            (!requantizing || AllowRequantize.IsChecked == true);
        SaveBlob.IsEnabled = idle && blob is not null;
        AllowRequantize.Visibility = requantizing ? Visibility.Visible : Visibility.Collapsed;
        AllowRequantize.IsEnabled = idle;
        PrecisionNote.Text = floatOutput
            ? "Dequantization makes a larger file. It cannot recover precision lost earlier."
            : requantizing ? "Quantizing an already compressed model can reduce quality." : "";
        Stop.IsEnabled = !idle;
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

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelJob();
    private void Format_Changed(object sender, RoutedEventArgs e) => RefreshControls();
}
