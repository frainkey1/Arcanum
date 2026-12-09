using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class GenerateMediaView : UserControl
{
    private readonly LocalMediaGenerator generator;
    private readonly string configurationPath;
    private readonly string bundledImageCheckpoint = Path.Combine(AppContext.BaseDirectory, "runtime", "diffusion",
        "stable-diffusion-v1-5-pruned-emaonly-Q4_0.gguf");
    private readonly Dictionary<Guid, MediaJob> latestJobByMessage = [];
    private CancellationTokenSource? activeCancellation;
    private Task? activeJob;

    public Func<MediaGenerationScope>? CaptureScope { get; set; }
    public Action<MediaGenerationResult, MediaGenerationScope>? ResultCompleted { get; set; }

    public GenerateMediaView(string dataDirectory, Func<CancellationToken, Task<IDisposable>> reserveRuntime)
    {
        InitializeComponent();
        generator = new LocalMediaGenerator(dataDirectory, reserveRuntime);
        configurationPath = Path.Combine(dataDirectory, "media-generation.json");
        LoadPack();
        var bundledWorker = Path.Combine(AppContext.BaseDirectory, "runtime", "diffusion", "sd-cli.exe");
        if (string.IsNullOrWhiteSpace(WorkerPath.Text) && File.Exists(bundledWorker))
            WorkerPath.Text = bundledWorker;
        GenerationMode.SelectedIndex = 0;
        PackConfiguration.IsExpanded = string.IsNullOrWhiteSpace(WorkerPath.Text)
            || (string.IsNullOrWhiteSpace(ImageCheckpoint.Text) && !File.Exists(bundledImageCheckpoint));
        RestoreJobs();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && VideoPreview.Source is not null)
                VideoPreview.Stop();
        };
    }

    public bool HasResultFor(Guid messageId) =>
        latestJobByMessage.TryGetValue(messageId, out var job) && File.Exists(job.Result?.Path);

    public bool ShowResultFor(Guid messageId)
    {
        if (!HasResultFor(messageId))
            return false;
        var job = latestJobByMessage[messageId];
        JobList.SelectedItem = job;
        JobList.ScrollIntoView(job);
        return true;
    }

    public async Task StopAsync()
    {
        activeCancellation?.Cancel();
        if (activeJob is { } pending)
            await pending;
        if (VideoPreview.Source is not null)
            VideoPreview.Close();
    }

    private MediaGenerationPack ReadPack() => new(WorkerPath.Text.Trim(), ImageCheckpoint.Text.Trim(),
        WanCheckpoint.Text.Trim(), WanEncoder.Text.Trim(), WanVae.Text.Trim(), FfmpegPath.Text.Trim());

    private void RestoreJobs()
    {
        try
        {
            foreach (var result in generator.ReadHistory())
            {
                var job = new MediaJob(result.Mode);
                job.SetResult(result);
                JobList.Items.Add(job);
                if (result.Scope.MessageId is { } messageId)
                    latestJobByMessage.TryAdd(messageId, job);
            }
            if (JobList.Items.Count > 0)
                JobResults.Visibility = Visibility.Visible;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            JobStatus.Text = $"Could not load generation history. {error.Message}";
        }
    }

    private void LoadPack()
    {
        try
        {
            if (!File.Exists(configurationPath))
                return;
            var pack = JsonSerializer.Deserialize<MediaGenerationPack>(File.ReadAllText(configurationPath));
            if (pack is null)
                return;
            WorkerPath.Text = pack.Worker ?? "";
            ImageCheckpoint.Text = pack.ImageCheckpoint ?? "";
            WanCheckpoint.Text = pack.WanCheckpoint ?? "";
            WanEncoder.Text = pack.WanEncoder ?? "";
            WanVae.Text = pack.WanVae ?? "";
            FfmpegPath.Text = pack.VideoEncoder ?? "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            JobStatus.Text = $"Could not load pack paths. {error.Message}";
        }
    }

    private void SavePack_Click(object sender, RoutedEventArgs e)
    {
        var pack = ReadPack();
        (string Path, ModelAssignment Assignment)[] weights =
        [
            (pack.ImageCheckpoint, ModelAssignment.StableDiffusion),
            (pack.WanCheckpoint, ModelAssignment.WanCheckpoint),
            (pack.WanEncoder, ModelAssignment.WanEncoder),
            (pack.WanVae, ModelAssignment.WanVae)
        ];
        foreach (var (path, assignment) in weights)
        {
            if (path.Length != 0 && ModelLibrary.AssignmentError(path, assignment) is { } error)
            {
                JobStatus.Text = error;
                return;
            }
        }
        var temporaryPath = configurationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configurationPath)!);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(pack));
            File.Move(temporaryPath, configurationPath, overwrite: true);
            JobStatus.Text = "Pack paths saved.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            JobStatus.Text = $"Could not save pack paths. {error.Message}";
        }
        finally
        {
            RemoveTemporaryFile(temporaryPath);
        }
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        var index = GenerationMode.SelectedIndex;
        var video = index == (int)MediaGenerationMode.TextToVideo;
        ImagePackFields.Visibility = video ? Visibility.Collapsed : Visibility.Visible;
        VideoPackFields.Visibility = video ? Visibility.Visible : Visibility.Collapsed;
        SourceField.Visibility = index == (int)MediaGenerationMode.ImageToImage ? Visibility.Visible : Visibility.Collapsed;
        ModeRequirements.Text = video
            ? "Wan 2.1 T2V 1.3B · 832 × 480 · about 2 seconds. Plan for 8 GB VRAM, 24 GB system RAM and 10 GB for pack files."
            : File.Exists(bundledImageCheckpoint)
                ? "Stable Diffusion 1.5 · 512 × 512 PNG. A blank checkpoint field uses the bundled Q4 model."
                : "Stable Diffusion 1.5 · 512 × 512 PNG. Choose a local checkpoint in the generation pack settings.";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox field })
            return;
        var filter = field == WorkerPath || field == FfmpegPath ? "Windows executable (*.exe)|*.exe"
            : field == SourceImage ? "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
            : field == ImageCheckpoint ? "Image checkpoint (*.safetensors;*.gguf)|*.safetensors;*.gguf"
            : field == WanEncoder ? "GGUF weights (*.gguf)|*.gguf" : "SafeTensors weights (*.safetensors)|*.safetensors";
        var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        var owner = Window.GetWindow(this);
        if (dialog.ShowDialog(owner) != true)
            return;
        ModelAssignment? assignment = field == ImageCheckpoint ? ModelAssignment.StableDiffusion
            : field == WanCheckpoint ? ModelAssignment.WanCheckpoint
            : field == WanEncoder ? ModelAssignment.WanEncoder
            : field == WanVae ? ModelAssignment.WanVae : null;
        if (assignment is { } role && ModelLibrary.AssignmentError(dialog.FileName, role) is { } error)
            MessagePrompt.Show(owner, error, "Generation weights", image: MessageBoxImage.Warning);
        else
            field.Text = dialog.FileName;
    }

    private void Source_Requested(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception error) { JobStatus.Text = $"Could not open this pack source. {error.Message}"; }
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (activeCancellation is not null || GenerationMode.SelectedIndex < 0)
            return;
        if (string.IsNullOrWhiteSpace(PromptInput.Text))
        {
            JobStatus.Text = "Enter a prompt.";
            PromptInput.Focus();
            return;
        }
        var mode = (MediaGenerationMode)GenerationMode.SelectedIndex;
        MediaGenerationScope scope;
        try
        {
            scope = CaptureScope?.Invoke() ?? default;
        }
        catch (Exception error) when (error is DbException or IOException or InvalidOperationException)
        {
            JobStatus.Text = $"Could not read the current chat turn. {error.Message}";
            return;
        }
        var pack = ReadPack();
        if (mode != MediaGenerationMode.TextToVideo &&
            pack.ImageCheckpoint.Length == 0 && File.Exists(bundledImageCheckpoint))
            pack = pack with { ImageCheckpoint = bundledImageCheckpoint };
        var request = new MediaGenerationRequest(mode, PromptInput.Text, pack, SourceImage.Text.Trim(), scope);
        using var cancellation = new CancellationTokenSource();
        activeCancellation = cancellation;
        var job = new MediaJob(mode);
        JobList.Items.Insert(0, job);
        JobResults.Visibility = Visibility.Visible;
        JobList.SelectedItem = job;
        GenerateButton.IsEnabled = false;
        PackConfiguration.IsEnabled = false;
        CancelButton.IsEnabled = true;
        JobProgress.Visibility = Visibility.Visible;

        activeJob = RunGenerationAsync(job, request, cancellation.Token);
        try
        {
            await activeJob;
        }
        finally
        {
            activeJob = null;
            activeCancellation = null;
            GenerateButton.IsEnabled = true;
            PackConfiguration.IsEnabled = true;
            CancelButton.IsEnabled = false;
            JobProgress.Visibility = Visibility.Collapsed;
            if (JobList.SelectedItem == job)
                ShowSelectedJob();
        }
        if (job.Result is { } result)
            ResultCompleted?.Invoke(result, result.Scope);
    }

    private async Task RunGenerationAsync(MediaJob job, MediaGenerationRequest request, CancellationToken cancellation)
    {
        JobStatus.Text = "Checking the generation request…";
        try
        {
            JobProgress.IsIndeterminate = true;
            JobProgress.Value = 0;
            var progress = new Progress<GenerationProgress>(update =>
            {
                if (cancellation.IsCancellationRequested || job.State != "Running")
                    return;
                JobStatus.Text = update.ToString();
                JobProgress.IsIndeterminate = update.Percentage is null;
                JobProgress.Value = update.Percentage ?? 0;
            });
            var result = await Task.Run(() => generator.GenerateAsync(request, cancellation, progress), cancellation);
            job.SetResult(result);
            if (result.Scope.MessageId is { } messageId)
                latestJobByMessage[messageId] = job;
            JobStatus.Text = "Generation complete · 100%";
        }
        catch (OperationCanceledException)
        {
            job.Complete("Cancelled", "Generation cancelled.");
            JobStatus.Text = job.Details;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
                                     or TimeoutException or InvalidOperationException or ArgumentException)
        {
            job.Complete("Failed", error.Message);
            JobStatus.Text = "Generation failed. See the job details below.";
        }
    }

    internal bool CancelCurrentGeneration()
    {
        if (activeCancellation is not { } running)
            return false;
        CancelButton.IsEnabled = false;
        JobStatus.Text = "Cancelling generation…";
        running.Cancel();
        return true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelCurrentGeneration();

    private void Job_Changed(object sender, SelectionChangedEventArgs e) => ShowSelectedJob();

    private void ShowSelectedJob()
    {
        if (VideoPreview.Source is not null)
            VideoPreview.Close();
        VideoPreview.Source = null;
        VideoPreview.Visibility = Visibility.Collapsed;
        PlayButton.Visibility = Visibility.Collapsed;
        ImagePreview.Source = null;
        ImagePreview.Visibility = Visibility.Collapsed;
        PreviewStatus.Text = "";
        var job = JobList.SelectedItem as MediaJob;
        SelectedJobStatus.Text = job?.Details ?? "";
        var result = job?.Result;
        ExportButton.IsEnabled = result is not null;
        if (result is null)
            return;

        try
        {
            if (result.Mode == MediaGenerationMode.TextToVideo)
            {
                VideoPreview.Source = new Uri(result.Path);
                VideoPreview.Visibility = Visibility.Visible;
                PlayButton.Visibility = Visibility.Visible;
            }
            else
            {
                using var stream = File.OpenRead(result.Path);
                var preview = new BitmapImage();
                preview.BeginInit();
                preview.CacheOption = BitmapCacheOption.OnLoad;
                preview.StreamSource = stream;
                preview.EndInit();
                preview.Freeze();
                ImagePreview.Source = preview;
                ImagePreview.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            PreviewStatus.Text = $"Could not open the preview. {error.Message}";
        }
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (VideoPreview.Source is null)
            return;
        PreviewStatus.Text = "";
        VideoPreview.Position = TimeSpan.Zero;
        VideoPreview.Play();
    }

    private void Video_Ended(object sender, RoutedEventArgs e)
    {
        VideoPreview.Pause();
        VideoPreview.Position = TimeSpan.Zero;
    }

    private void Video_Failed(object sender, ExceptionRoutedEventArgs e) =>
        PreviewStatus.Text = $"Windows could not play this MP4. {e.ErrorException.Message}";

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (JobList.SelectedItem is not MediaJob { Result: { } result } job)
            return;
        var video = result.Mode == MediaGenerationMode.TextToVideo;
        var dialog = new SaveFileDialog
        {
            Filter = video ? "MP4 video (*.mp4)|*.mp4" : "PNG image (*.png)|*.png",
            DefaultExt = video ? ".mp4" : ".png",
            FileName = video ? "generated-video" : "generated-image",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        var temporaryPath = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var source = File.OpenRead(result.Path))
            await using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await source.CopyToAsync(target);
            File.Move(temporaryPath, dialog.FileName, overwrite: true);
            if (JobList.SelectedItem == job)
                PreviewStatus.Text = $"Saved {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (JobList.SelectedItem == job)
                PreviewStatus.Text = $"Could not export the file. {error.Message}";
        }
        finally
        {
            RemoveTemporaryFile(temporaryPath);
        }
    }

    private static void RemoveTemporaryFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class MediaJob(MediaGenerationMode mode) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string State { get; private set; } = "Running";
        public string Description => Result is { } result
            ? $"{Title} · {result.CompletedAt.ToLocalTime():g}"
            : $"{Title} · {State}";
        public string Details { get; private set; } = "";
        public MediaGenerationResult? Result { get; private set; }

        private string Title => mode switch
        {
            MediaGenerationMode.ImageToImage => "Image to image",
            MediaGenerationMode.TextToVideo => "Text to video",
            _ => "Text to image"
        };

        public void SetResult(MediaGenerationResult result)
        {
            Result = result;
            Complete("Complete", "Ready to preview or export.");
        }

        public void Complete(string state, string details)
        {
            State = state;
            Details = details;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
        }
    }
}
