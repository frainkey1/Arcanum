using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Arcanum.LocalServices;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class SubtitleMediaView : UserControl
{
    private readonly Func<LocalMediaFiles> files;
    private readonly Func<string, CancellationToken, IProgress<GenerationProgress>, Task<string>> transcribe;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(175) };
    private CancellationTokenSource? job;
    private Task operation = Task.CompletedTask;
    private string? source;
    private string? importedSrt;
    private LocalMediaInfo? media;
    private SubtitleTrack? previewTrack;
    private bool previewDirty = true;
    private bool updatingPosition;
    private bool playing;

    internal SubtitleMediaView(Func<LocalMediaFiles> files, Func<string, CancellationToken, IProgress<GenerationProgress>, Task<string>> transcribe)
    {
        this.files = files;
        this.transcribe = transcribe;
        InitializeComponent();
        timer.Tick += (_, _) => UpdatePreview();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && PlayButton.IsEnabled)
                timer.Start();
            else if (!IsVisible)
            {
                timer.Stop();
                PausePreview();
            }
        };
    }

    internal bool CancelJob()
    {
        if (job is null)
            return false;
        job.Cancel();
        return true;
    }

    internal async Task StopAsync()
    {
        CancelJob();
        timer.Stop();
        Player.Close();
        await operation;
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Open audio or video", Filter = LocalMediaFiles.FileFilter };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await OpenMediaAsync(dialog.FileName);
    }

    internal Task OpenMediaAsync(string path) => RunAsync("Reading media tracks…", async token =>
    {
        var inspected = await files().InspectAsync(path, token);
        if (!inspected.Video && !inspected.Audio)
            throw new InvalidDataException("This file has no audio or video tracks.");
        source = path;
        media = inspected;
        SourceName.Text = Path.GetFileName(path);
        SourceName.ToolTip = path;
        TrackPicker.ItemsSource = inspected.Subtitles;
        TrackPicker.SelectedIndex = inspected.Subtitles.Count > 0 ? 0 : -1;
        TrackRow.Visibility = inspected.Subtitles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TranscribeButton.IsEnabled = inspected.Audio;
        EmbedButton.IsEnabled = BurnButton.IsEnabled = inspected.Video;
        PausePreview();
        timer.Stop();
        PlayButton.IsEnabled = SeekBar.IsEnabled = false;
        Player.Close();
        PreviewPanel.Visibility = inspected.Video ? Visibility.Visible : Visibility.Collapsed;
        if (inspected.Video)
        {
            Player.Source = new Uri(path, UriKind.Absolute);
            Player.Play();
            Player.Pause();
        }
        return inspected.Subtitles.Count == 0 ? "No embedded subtitles found." : $"{inspected.Subtitles.Count} embedded subtitle track(s).";
    });

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Import SubRip captions", Filter = "SubRip subtitles (*.srt)|*.srt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await RunAsync("Reading captions…", async token =>
            {
                if (!ConfirmReplace())
                    return "";
                if (new FileInfo(dialog.FileName).Length > SubtitleTrack.MaxTextLength * 4L)
                    throw new InvalidDataException("Choose a smaller subtitle file.");
                SetCaptions(SubtitleTrack.Parse(await File.ReadAllTextAsync(dialog.FileName, token)));
                importedSrt = Path.GetFullPath(dialog.FileName);
                return "Subtitles imported.";
            });
    }

    private async void Extract_Click(object sender, RoutedEventArgs e)
    {
        if (source is { } file && TrackPicker.SelectedItem is EmbeddedSubtitle stream && ConfirmReplace())
            await RunAsync("Extracting embedded subtitles…", async token =>
            {
                SetCaptions(await files().ExtractAsync(file, stream, token));
                importedSrt = null;
                return "Subtitle track extracted.";
            });
    }

    private async void Transcribe_Click(object sender, RoutedEventArgs e)
    {
        if (source is { } file && media is { Audio: true } info && ConfirmReplace())
            await RunAsync("Transcribing audio…", async token =>
            {
                var progress = JobProgress(token);
                SetCaptions(SubtitleTrack.Parse(await files().TranscribeAsync(file, info.Duration,
                    (path, current) => transcribe(path, current, progress), token)));
                importedSrt = null;
                return "Transcription is ready to review · 100%";
            });
    }

    private void Shift_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!decimal.TryParse(OffsetInput.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var seconds) ||
                Math.Abs(seconds) > 86_400)
                throw new InvalidDataException("Enter a positive or negative offset up to 24 hours in seconds.");
            var track = Captions().Shift((long)Math.Round(seconds * 1000));
            if (track.Cues.Count == 0)
                throw new InvalidDataException("That offset shifts every caption before the video starts.");
            SetCaptions(track);
            SubtitleStatus.Text = "Caption timings updated.";
        }
        catch (InvalidDataException error)
        {
            SubtitleStatus.Text = error.Message;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("Saving captions…", async token =>
        {
            var track = Captions();
            if (SaveDialog("Save subtitles", "SubRip subtitles (*.srt)|*.srt", "srt", "") is not { } path)
                return "";
            if (!Path.GetExtension(path).Equals(".srt", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Save with an .srt extension.");
            if (string.Equals(Path.GetFullPath(path), importedSrt, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a different name to keep the imported subtitles.");
            var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".arcanum-{Guid.NewGuid():N}.srt");
            try
            {
                await File.WriteAllTextAsync(temporary, track.ToSubRip(), new UTF8Encoding(false), token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }
            return $"Saved {Path.GetFileName(path)}.";
        });

    private async void Embed_Click(object sender, RoutedEventArgs e) => await ExportVideoAsync(burnIn: false);
    private async void Burn_Click(object sender, RoutedEventArgs e) => await ExportVideoAsync(burnIn: true);

    private Task ExportVideoAsync(bool burnIn) => RunAsync("Exporting video…", async token =>
    {
        if (source is not { } file || media is not { Video: true } info)
            throw new InvalidOperationException("Open a video before adding subtitles.");
        var track = Captions();
        if (SaveDialog("Save subtitled video", "MP4 video (*.mp4)|*.mp4|Matroska video (*.mkv)|*.mkv",
            "mp4", " - subtitled") is not { } path)
            return "";
        await files().CombineAsync(file, track, path, burnIn, token, JobProgress(token), info.Duration);
        return $"Saved {Path.GetFileName(path)} · 100%";
    });

    private IProgress<GenerationProgress> JobProgress(CancellationToken token) =>
        new Progress<GenerationProgress>(update =>
        {
            if (job?.Token != token || token.IsCancellationRequested)
                return;
            SubtitleStatus.Text = update.ToString();
            SubtitleJobProgress.IsIndeterminate = update.Percentage is null;
            SubtitleJobProgress.Value = update.Percentage ?? 0;
        });

    private string? SaveDialog(string title, string filter, string defaultExtension, string suffix)
    {
        var dialog = new SaveFileDialog
        {
            Title = title, Filter = filter, DefaultExt = defaultExtension, AddExtension = true,
            FileName = source is null ? "Captions" : Path.GetFileNameWithoutExtension(source) + suffix
        };
        return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
    }

    private bool ConfirmReplace() => string.IsNullOrWhiteSpace(CaptionInput.Text) ||
        MessagePrompt.Show(Window.GetWindow(this), "Replace the captions currently in the editor?", "Replace captions",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private SubtitleTrack Captions()
    {
        var track = SubtitleTrack.Parse(CaptionInput.Text);
        return track.Cues.Count > 0 ? track : throw new InvalidDataException("Add at least one caption.");
    }

    private void SetCaptions(SubtitleTrack track)
    {
        if (track.Cues.Count == 0)
            throw new InvalidDataException("No timed captions were found.");
        var text = track.ToSubRip();
        if (text.Length > SubtitleTrack.MaxTextLength)
            throw new InvalidDataException("The subtitle track exceeds the editor size limit.");
        CaptionInput.Text = text;
        CaptionInput.CaretIndex = 0;
    }

    private Task RunAsync(string status, Func<CancellationToken, Task<string>> action)
    {
        if (job is not null)
            return operation;
        var stop = new CancellationTokenSource();
        job = stop;
        Fields.IsEnabled = false;
        StopJobButton.IsEnabled = true;
        SubtitleStatus.Text = status;
        SubtitleJobProgress.Value = 0;
        SubtitleJobProgress.IsIndeterminate = true;
        SubtitleJobProgress.Visibility = Visibility.Visible;
        operation = ExecuteAsync();
        return operation;

        async Task ExecuteAsync()
        {
            await Task.Yield();
            try { SubtitleStatus.Text = await action(stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { SubtitleStatus.Text = "Stopped."; }
            catch (Exception error) when (ProjectResearchView.IsProjectError(error) ||
                error is TimeoutException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
            {
                SubtitleStatus.Text = error.Message;
            }
            finally
            {
                job = null;
                SubtitleJobProgress.Visibility = Visibility.Collapsed;
                stop.Dispose();
                Fields.IsEnabled = true;
                StopJobButton.IsEnabled = false;
            }
        }
    }

    private void Player_Opened(object sender, RoutedEventArgs e)
    {
        if (!Player.NaturalDuration.HasTimeSpan)
            return;
        SeekBar.Maximum = Player.NaturalDuration.TimeSpan.TotalSeconds;
        SeekBar.IsEnabled = PlayButton.IsEnabled = true;
        if (IsVisible)
            timer.Start();
        UpdatePreview();
    }

    private void Player_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        SeekBar.IsEnabled = PlayButton.IsEnabled = false;
        SubtitleStatus.Text = "Windows could not preview this video. You can still edit and export its captions.";
    }

    private void Player_Ended(object sender, RoutedEventArgs e) => PausePreview();

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (playing)
        {
            PausePreview();
            return;
        }
        if (Player.NaturalDuration.HasTimeSpan && Player.Position >= Player.NaturalDuration.TimeSpan)
            Player.Position = TimeSpan.Zero;
        Player.Play();
        playing = true;
        PlayButton.Content = "Pause";
    }

    private void PausePreview()
    {
        if (!playing)
            return;
        Player.Pause();
        playing = false;
        PlayButton.Content = "Play";
    }

    private void Seek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updatingPosition || Player is null || !SeekBar.IsEnabled)
            return;
        Player.Position = TimeSpan.FromSeconds(e.NewValue);
        UpdatePreview();
    }

    private void CaptionInput_Changed(object sender, TextChangedEventArgs e) => previewDirty = true;

    private void UpdatePreview()
    {
        if (previewDirty)
        {
            previewDirty = false;
            try { previewTrack = SubtitleTrack.Parse(CaptionInput.Text); }
            catch (InvalidDataException) { previewTrack = null; }
        }
        var position = Player.Position;
        var milliseconds = (long)position.TotalMilliseconds;
        updatingPosition = true;
        SeekBar.Value = position.TotalSeconds;
        updatingPosition = false;
        TimeLabel.Text = position.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        PreviewCaption.Text = previewTrack is null ? "" : string.Join("\n",
            previewTrack.Cues.TakeWhile(cue => cue.Start <= milliseconds).Where(cue => cue.End > milliseconds).Select(cue => cue.Text));
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelJob();
}

