using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Arcanum.LocalServices;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal partial class MusicMediaView : UserControl
{
    private readonly string library;
    private CancellationTokenSource? job;
    private Task operation = Task.CompletedTask;
    private string? target;
    private bool playing;
    private string? lastDraftDescription;
    private SongRequest? lastSong;
    private TimeSpan? lastDraftDuration;

    public MusicMediaView(string library)
    {
        this.library = Path.GetFullPath(library);
        InitializeComponent();
        UpdateGenerateLabel();
        ShowLatestSavedSong();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Pause(); };
    }

    public async Task StopAsync()
    {
        CancelJob();
        ClosePlayer();
        await operation;
    }

    private void Instrumental_Changed(object sender, RoutedEventArgs e)
    {
        if (LyricsField is not null)
            LyricsField.IsEnabled = MusicInstrumental.IsChecked != true;
        UpdateGenerateLabel();
    }

    private void Lyrics_Changed(object sender, TextChangedEventArgs e) => UpdateGenerateLabel();

    private string SelectedLanguage => MusicLanguage.SelectedValue as string ?? "en";
    private bool NeedsLyricsDraft => MusicInstrumental.IsChecked != true && string.IsNullOrWhiteSpace(MusicLyrics.Text);

    private void UpdateGenerateLabel()
    {
        if (GenerateMusic is not null)
            GenerateMusic.Content = NeedsLyricsDraft ? "Draft lyrics" : "Generate song";
    }

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (job is not null)
            return;

        var description = MusicPrompt.Text;
        var language = SelectedLanguage;
        if (string.IsNullOrWhiteSpace(description))
        {
            MusicStatus.Text = "Enter a song description.";
            return;
        }
        if (NeedsLyricsDraft)
        {
            await DraftAsync(description, language);
            return;
        }
        if (!int.TryParse(MusicLength.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length is < 10 or > 180)
        {
            MusicStatus.Text = "Enter a song length of 10–180 seconds.";
            return;
        }
        await GenerateAsync(new SongRequest(description, MusicLyrics.Text, MusicInstrumental.IsChecked == true, length, language));
    }

    private void ClearText_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TextBox field })
        {
            field.SelectAll();
            field.SelectedText = "";
            field.Focus();
        }
    }

    private async void RetryLyrics_Click(object sender, RoutedEventArgs e)
    {
        if (lastDraftDescription is { } description && MusicInstrumental.IsChecked != true)
            await DraftAsync(description, SelectedLanguage);
    }

    private async void RetrySong_Click(object sender, RoutedEventArgs e)
    {
        if (lastSong is { } attempt)
            await GenerateAsync(attempt with { VocalLanguage = SelectedLanguage });
    }

    private AceStepMusic Connect()
    {
        if (!Uri.TryCreate(MusicEndpoint.Text.Trim(), UriKind.Absolute, out var endpoint))
            throw new InvalidOperationException("Enter the local ACE-Step server address.");
        return new AceStepMusic(endpoint, MusicKey.Password);
    }

    private Task DraftAsync(string description, string language) =>
        RunMusicJobAsync("Drafting lyrics · ~0%", async stop =>
        {
            lastDraftDescription = description;
            RetryLyrics.Visibility = Visibility.Visible;
            var client = Connect();
            var watch = Stopwatch.StartNew();
            var typicalSeconds = Math.Max(2, lastDraftDuration?.TotalSeconds ?? 40);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (_, _) =>
            {
                if (job != stop || stop.IsCancellationRequested)
                    return;
                var percent = Math.Min(95, (int)(100 * watch.Elapsed.TotalSeconds / typicalSeconds));
                MusicJobProgress.Value = percent;
                MusicStatus.Text = $"Drafting lyrics · ~{percent}%";
            };
            MusicJobProgress.IsIndeterminate = false;
            timer.Start();
            try
            {
                var lyrics = await client.DraftLyricsAsync(description, language, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                lastDraftDuration = watch.Elapsed;
                MusicLyrics.Text = lyrics;
                MusicStatus.Text = "Lyrics drafted · 100%. Review or edit them, then select Generate song.";
            }
            finally { timer.Stop(); }
        });

    private Task GenerateAsync(SongRequest request) =>
        RunMusicJobAsync("Connecting to ACE-Step…", async stop =>
        {
            lastSong = request;
            RetrySong.Visibility = Visibility.Visible;
            var client = Connect();
            var progress = new Progress<GenerationProgress>(update =>
            {
                if (job == stop && !stop.IsCancellationRequested)
                {
                    MusicStatus.Text = update.ToString();
                    MusicJobProgress.IsIndeterminate = update.Percentage is null;
                    MusicJobProgress.Value = update.Percentage ?? 0;
                }
            });
            var result = await client.GenerateAsync(request, library, progress, stop.Token);
            SetSavedSong(result);
            MusicStatus.Text = "Song saved · 100%";
        });

    private Task RunMusicJobAsync(string status, Func<CancellationTokenSource, Task> action)
    {
        if (job is not null)
            return operation;
        var stop = new CancellationTokenSource();
        job = stop;
        MusicFields.IsEnabled = MusicResult.IsEnabled = false;
        StopMusic.Visibility = Visibility.Visible;
        MusicStatus.Text = status;
        MusicJobProgress.Value = 0;
        MusicJobProgress.IsIndeterminate = true;
        MusicJobProgress.Visibility = Visibility.Visible;
        operation = RunAsync();
        return operation;

        async Task RunAsync()
        {
            await Task.Yield();
            try
            {
                await action(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                MusicStatus.Text = "Stopped waiting. The local server may still be processing the request.";
            }
            catch (Exception error) when (ProjectResearchView.IsProjectError(error) || error is TimeoutException)
            {
                MusicStatus.Text = error.Message;
            }
            finally
            {
                job = null;
                stop.Dispose();
                StopMusic.Visibility = Visibility.Collapsed;
                MusicJobProgress.Visibility = Visibility.Collapsed;
                MusicFields.IsEnabled = MusicResult.IsEnabled = true;
            }
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelJob();

    private void CancelJob()
    {
        StopMusic.Visibility = Visibility.Collapsed;
        job?.Cancel();
    }

    private void SetSavedSong(string? path)
    {
        ClosePlayer();
        target = path;
        MusicResult.Visibility = path is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClosePlayer()
    {
        Pause();
        MusicPlayer.Close();
        MusicPlayer.Source = null;
    }

    private void ShowLatestSavedSong()
    {
        try
        {
            if (Directory.Exists(library))
            {
                var latest = Directory.EnumerateFiles(library, "Song-*.wav")
                    .OrderByDescending(path => File.GetLastWriteTimeUtc(path)).FirstOrDefault();
                SetSavedSong(latest);
            }
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error)) { MusicStatus.Text = error.Message; }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(library) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error) || error is Win32Exception)
        {
            MusicStatus.Text = $"Could not open the saved songs folder. {error.Message}";
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (job is not null || target is not { } file || Window.GetWindow(this) is not { } owner)
            return;
        var dialog = new DeleteConfirmationDialog(owner, "Delete song",
            $"Move this saved song to the Recycle Bin?\n\n{Path.GetFileName(file)}");
        if (dialog.ShowDialog() != true)
            return;

        ClosePlayer();
        try
        {
            if (File.Exists(file))
                FileSystem.DeleteFile(file, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            SetSavedSong(null);
            MusicStatus.Text = "Saved song deleted.";
            ShowLatestSavedSong();
        }
        catch (OperationCanceledException)
        {
            MusicStatus.Text = "Deletion cancelled.";
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error))
        {
            MusicStatus.Text = $"Could not delete the saved song. {error.Message}";
        }
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (target is null)
            return;
        if (playing)
        {
            Pause();
            return;
        }
        var uri = new Uri(target, UriKind.Absolute);
        if (MusicPlayer.Source != uri)
            MusicPlayer.Source = uri;
        MusicPlayer.Play();
        playing = true;
        PlayMusic.Content = "Pause";
    }

    private void Pause()
    {
        if (!playing)
            return;
        MusicPlayer.Pause();
        playing = false;
        PlayMusic.Content = "Play";
    }

    private void Playback_Ended(object sender, RoutedEventArgs e)
    {
        Pause();
        MusicPlayer.Position = TimeSpan.Zero;
    }

    private void Playback_Failed(object sender, ExceptionRoutedEventArgs e)
    {
        Pause();
        MusicStatus.Text = "Windows could not preview the WAV. You can still export it.";
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (target is not { } file)
            return;
        var dialog = new SaveFileDialog
        {
            Title = "Export song", Filter = "WAV audio (*.wav)|*.wav", DefaultExt = "wav", FileName = "Arcanum song"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            if (!Path.GetExtension(dialog.FileName).Equals(".wav", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Use the .wav extension for this track.");
            if (Path.GetFullPath(dialog.FileName).Equals(file, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a different path to preserve the saved track.");
            File.Copy(file, dialog.FileName, overwrite: true);
            MusicStatus.Text = $"Saved {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception error) when (ProjectResearchView.IsProjectError(error)) { MusicStatus.Text = error.Message; }
    }
}

