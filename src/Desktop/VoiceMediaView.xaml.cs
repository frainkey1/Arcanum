using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Arcanum.Core;
using Arcanum.LocalServices;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;

namespace Arcanum.Desktop;

public partial class VoiceMediaView : System.Windows.Controls.UserControl
{
    private static readonly string[] AudioExtensions = [".wav", ".mp3", ".flac", ".ogg"];
    private static readonly DeviceChoice[] Languages =
    [
        new("en", "English"), new("auto", "Auto-detect"), new("es", "Spanish"),
        new("fr", "French"), new("de", "German"), new("it", "Italian"), new("pt", "Portuguese"),
        new("zh", "Chinese"), new("ja", "Japanese"), new("ko", "Korean")
    ];

    private readonly Action<string> insertDraft;
    private readonly Func<string, CancellationToken, Task<string?>> sendVoiceTurn;
    private readonly Func<CancellationToken, Task<IDisposable>> reserveRuntime;
    private readonly string settingsPath;
    private readonly string bundledPack;
    private readonly string userPack;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly System.Windows.Controls.ComboBox microphoneChoice = Choice("Microphone");
    private readonly System.Windows.Controls.ComboBox voiceChoice = Choice("Windows voice");
    private readonly System.Windows.Controls.ComboBox speakerChoice = Choice("Speaker");
    private readonly System.Windows.Controls.ComboBox languageChoice = Choice("Transcription language");
    private readonly TextBlock settingsStatus = new() { TextWrapping = TextWrapping.Wrap };
    private IReadOnlyList<VoiceRecording.Microphone> microphones = [];
    private SpeechSettings settings;
    internal Func<bool>? MicrophoneAllowed { get; set; }
    private bool updatingDeviceChoices;
    private VoiceRecording? recording;
    private bool holdingToTalk;
    private CancellationTokenSource? operationCancellation;
    private Task operation = Task.CompletedTask;

    internal VoiceMediaView(string dataDirectory, Action<string> insertDraft,
        Func<string, CancellationToken, Task<string?>> sendVoiceTurn, Func<CancellationToken, Task<IDisposable>> reserveRuntime,
        LocalVoiceSynthesis localVoice)
    {
        this.insertDraft = insertDraft;
        this.sendVoiceTurn = sendVoiceTurn;
        this.reserveRuntime = reserveRuntime;
        this.localVoice = localVoice;
        settingsPath = Path.Combine(dataDirectory, "speech-settings.json");
        bundledPack = Path.Combine(AppContext.BaseDirectory, "runtime", "speech", WhisperSpeechWorker.PackVersion);
        userPack = Path.Combine(dataDirectory, "speech", WhisperSpeechWorker.PackVersion);
        settings = ReadSettings();
        InitializeComponent();
        DeviceSettings = CreateDeviceSettings();
        timer.Tick += Timer_Tick;
        Unloaded += (_, _) =>
        {
            if (ComposerMode is null)
                StopCurrentActivity();
        };
        IsVisibleChanged += (_, change) =>
        {
            if (change.NewValue is false && ComposerMode is null)
                StopCurrentActivity();
        };
        RefreshVoiceControls();
    }

    public FrameworkElement DeviceSettings { get; }

    public async Task StopAsync()
    {
        StopCurrentActivity();
        await Task.WhenAll(operation, playbackRender);
    }

    internal Func<ChatWorkspace> CurrentChatWorkspace { private get; init; } = () => ChatWorkspace.Chat;

    public void PlayReply(string text, ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (recording is not null || operationCancellation is not null)
        {
            SetStatus(recording is null ? "Finish or stop the current voice turn first." : "Finish or stop recording before playing the reply.");
            return;
        }
        _ = StartPlaybackAsync(text, CancellationToken.None, workspace);
    }

    internal bool StopCurrentActivity()
    {
        if (recording is null && !IsSpeaking && operationCancellation is null && ComposerMode is null)
            return false;
        CancelRecording();
        StopPlayback();
        operationCancellation?.Cancel();
        SetStatus("Stopped. Microphone off.");
        FinishComposerMode();
        return true;
    }

    public async Task<string> TranscribeMediaAsync(string path, CancellationToken token)
    {
        var transcript = await TranscribeFileAsync(path, token).ConfigureAwait(false);
        return transcript.TimestampedText;
    }

    internal async Task<string> TranscribeSubRipAsync(string path, CancellationToken token, IProgress<GenerationProgress>? progress = null)
    {
        var transcript = await TranscribeFileAsync(path, token, progress).ConfigureAwait(false);
        return transcript.SubRip;
    }

    private async Task<SpeechTranscript> TranscribeFileAsync(string path, CancellationToken token, IProgress<GenerationProgress>? progress = null)
    {
        if (!AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a WAV, MP3, FLAC, or Ogg Vorbis recording.");
        await using var audio = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 262144, useAsync: true);
        return await TranscribeAsync(audio, token, progress).ConfigureAwait(false);
    }

    private Task<SpeechTranscript> TranscribeAsync(Stream audio, CancellationToken token, IProgress<GenerationProgress>? progress = null)
    {
        var snapshot = settings;
        return WhisperSpeechWorker.TranscribeAsync(ResolvePack(snapshot), snapshot.Language, audio, token, progress);
    }

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (recording is not null)
        {
            await FinishRecordingAsync();
            return;
        }

        StartRecording();
    }

    private void StartRecording()
    {
        StopPlayback();
        try
        {
            if (MicrophoneAllowed?.Invoke() == false)
                throw new InvalidOperationException("Microphone access is paused in Settings → Permissions.");
            var available = VoiceRecording.GetMicrophones();
            var device = settings.MicrophoneId is null
                ? available.FirstOrDefault()
                : available.FirstOrDefault(option => MicrophoneKey(option) == settings.MicrophoneId);
            if (device is null)
                throw new InvalidOperationException("Connect a microphone or choose an available one in Settings → Devices.");
            if (!WhisperSpeechWorker.HasModel(ResolvePack(settings), settings.Language))
                throw new InvalidOperationException("Install or select a verified speech pack in Settings → Devices before recording.");

            recording = VoiceRecording.Start(device.Id);
            timer.Start();
            SetStatus(ComposerMode switch
            {
                ComposerVoiceMode.Conversation => "Listening… Microphone on.",
                ComposerVoiceMode.Dictation => "Dictating… Microphone on.",
                _ => "Recording…"
            });
        }
        catch (Exception error) when (IsVoiceError(error))
        {
            SetStatus(error.Message);
        }
        RefreshVoiceControls();
    }

    private void PushToTalk_Down(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (recording is not null || operationCancellation is not null || !PushToTalkButton.CaptureMouse())
            return;
        PushToTalkButton.Focus();
        BeginPushToTalk();
    }

    private async void PushToTalk_Up(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        await EndPushToTalkAsync();
    }

    private void PushToTalk_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space)
            return;
        e.Handled = true;
        if (!e.IsRepeat && recording is null && operationCancellation is null)
            BeginPushToTalk();
    }

    private async void PushToTalk_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space)
            return;
        e.Handled = true;
        await EndPushToTalkAsync();
    }

    private async void PushToTalk_Release(object sender, RoutedEventArgs e) => await EndPushToTalkAsync();

    private void BeginPushToTalk()
    {
        holdingToTalk = true;
        StartRecording();
        if (recording is null)
            ReleasePushToTalk();
    }

    private async Task EndPushToTalkAsync()
    {
        if (!holdingToTalk)
            return;
        ReleasePushToTalk();
        await FinishRecordingAsync();
    }

    private void ReleasePushToTalk()
    {
        holdingToTalk = false;
        if (PushToTalkButton.IsMouseCaptured)
            PushToTalkButton.ReleaseMouseCapture();
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Audio recordings (*.wav;*.mp3;*.flac;*.ogg)|*.wav;*.mp3;*.flac;*.ogg",
            CheckFileExists = true,
            Title = "Transcribe an audio file"
        };
        if (dialog.ShowDialog(System.Windows.Window.GetWindow(this)) != true)
            return;

        await OpenAudioAsync(dialog.FileName);
    }

    internal Task OpenAudioAsync(string path)
    {
        if (recording is not null || operationCancellation is not null)
            return Task.CompletedTask;
        StopPlayback();
        return StartOperation(async token =>
        {
            SpeechTranscript transcript;
            using (await reserveRuntime(token))
            {
                SetStatus("Transcribing audio locally… Microphone off.");
                transcript = await TranscribeFileAsync(path, token, VoiceProgress(token));
            }

            token.ThrowIfCancellationRequested();
            DisplayTranscript(transcript);
        });
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        try
        {
            if (recording is not null)
            {
                recording.ReadAvailable();
                var autoSend = ComposerMode == ComposerVoiceMode.Conversation ||
                    ComposerMode is null && ConversationMode.IsChecked == true;
                if (recording.IsAtLimit || (!holdingToTalk && autoSend && recording.TurnEnded))
                {
                    await FinishRecordingAsync();
                    return;
                }
                if (ComposerMode is null)
                    SetStatus($"Recording… {recording.Duration:mm\\:ss}");
            }
            else if (player?.Finished == true)
            {
                var preview = IsPreviewing;
                StopPlayback(previewUsesWindowsFallback ? "Preview finished using a Windows voice." : "Preview finished.");
                if (preview)
                    return;
                if (ComposerMode == ComposerVoiceMode.Conversation)
                    ResumeComposerListening();
                else
                    SetStatus("Playback finished. Microphone off.");
            }
        }
        catch (Exception error) when (IsVoiceError(error))
        {
            CancelRecording();
            var preview = IsPreviewing;
            StopPlayback(error.Message);
            if (preview)
                return;
            SetStatus(error.Message);
            FinishComposerMode();
        }
    }

    private async Task FinishRecordingAsync()
    {
        ReleasePushToTalk();
        using var captured = recording;
        recording = null;
        timer.Stop();
        if (captured is null)
            return;

        MemoryStream wave;
        try
        {
            wave = captured.Finish();
        }
        catch (Exception error) when (IsVoiceError(error))
        {
            SetStatus(error.Message);
            FinishComposerMode();
            return;
        }
        finally
        {
            captured.Dispose();
            RefreshVoiceControls();
        }

        using (wave)
        {
            if (wave.Length < 3244)
            {
                SetStatus("No recording to transcribe. Microphone off.");
                FinishComposerMode();
                return;
            }

            var mode = ComposerMode;
            var sendWhenTranscribed = ConversationMode.IsChecked == true;
            await StartOperation(async token =>
            {
                SpeechTranscript transcript;
                using (await reserveRuntime(token))
                {
                    SetStatus("Transcribing recording locally… Microphone off.");
                    transcript = await TranscribeAsync(wave, token, VoiceProgress(token));
                }

                token.ThrowIfCancellationRequested();
                await DeliverRecordingAsync(transcript, mode, sendWhenTranscribed, token);
            });
            if (mode == ComposerVoiceMode.Dictation)
                FinishComposerMode();
            else if (mode == ComposerVoiceMode.Conversation)
                ResumeComposerListening();
        }
    }

    internal async Task DeliverRecordingAsync(SpeechTranscript transcript, ComposerVoiceMode? mode, bool sendWhenTranscribed,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode is null)
            DisplayTranscript(transcript);
        if (transcript.PlainText.Length == 0)
        {
            if (mode is not null)
                SetStatus("No speech detected. Microphone off.");
            return;
        }
        if (mode == ComposerVoiceMode.Dictation)
        {
            insertDraft(transcript.PlainText);
            SetStatus("Dictation added to the draft. Microphone off.");
        }
        else if (mode == ComposerVoiceMode.Conversation || sendWhenTranscribed)
            await SendAndReadAsync(transcript.PlainText, token);
    }

    private void CancelRecording()
    {
        ReleasePushToTalk();
        recording?.Dispose();
        recording = null;
        if (player is null)
            timer.Stop();
        RefreshVoiceControls();
    }

    private Task StartOperation(Func<CancellationToken, Task> action)
    {
        if (operationCancellation is not null)
            return operation;
        var cancellation = new CancellationTokenSource();
        operationCancellation = cancellation;
        SetStatus("Waiting for local runtime… Microphone off.");
        RefreshVoiceControls();
        operation = RunAsync();
        return operation;

        async Task RunAsync()
        {
            try { await action(cancellation.Token); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                SetStatus("Stopped. Microphone off.");
            }
            catch (Exception error) when (IsVoiceError(error))
            {
                SetStatus(error.Message);
                FinishComposerMode();
            }
            finally
            {
                operationCancellation = null;
                cancellation.Dispose();
                RefreshVoiceControls();
            }
        }
    }

    private void DisplayTranscript(SpeechTranscript transcript)
    {
        if (transcript.PlainText.Length == 0)
        {
            Transcript.Clear();
            SetStatus("No speech detected. Microphone off.");
            return;
        }
        Transcript.Text = transcript.TimestampedText;
        SetStatus("Transcript ready to edit · 100%. Microphone off.");
    }

    private async Task SendAndReadAsync(string prompt, CancellationToken token)
    {
        SetStatus("Waiting for the chat reply… Microphone off.");
        var workspace = CurrentChatWorkspace();
        var reply = await sendVoiceTurn(prompt, token);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(reply))
        {
            SetStatus("No reply to read. Check the chat for its status.");
            FinishComposerMode();
            return;
        }
        await StartPlaybackAsync(reply, token, workspace);
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopCurrentActivity();

    private void Play_Click(object sender, RoutedEventArgs e) => PlayReply(PromptText());

    private async void Ask_Click(object sender, RoutedEventArgs e)
    {
        var prompt = PromptText();
        if (prompt.Length > 0)
            await StartOperation(token => SendAndReadAsync(prompt, token));
    }

    private void Insert_Click(object sender, RoutedEventArgs e)
    {
        var prompt = PromptText();
        if (prompt.Length > 0)
            insertDraft(prompt);
    }

    private string PromptText() => TimestampPrefix().Replace(Transcript.Text, "").Trim();

    private void Transcript_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e) => RefreshVoiceControls();
    private void ConversationMode_Changed(object sender, RoutedEventArgs e) => RefreshVoiceControls();

    private void RefreshVoiceControls()
    {
        if (PlayButton is null)
            return;

        var busy = operationCancellation is not null;
        var capturing = recording is not null;
        var playing = IsSpeaking;
        var hasTranscript = PromptText().Length > 0;
        RecordButton.Content = capturing ? "Finish recording" : "Record";
        RecordButton.IsEnabled = !busy && !holdingToTalk;
        PushToTalkButton.IsEnabled = !busy && (!capturing || holdingToTalk);
        OpenButton.IsEnabled = !capturing && !busy && !playing;
        StopButton.IsEnabled = capturing || busy || playing;
        InsertButton.IsEnabled = hasTranscript && !busy && !capturing;
        AskButton.IsEnabled = hasTranscript && !busy && !capturing && !playing;
        PlayButton.IsEnabled = hasTranscript && !busy && !capturing && !playing;
        ConversationMode.IsEnabled = !capturing && !busy;
        if (ComposerMode is not null)
            ComposerVoiceChanged?.Invoke();
    }

    private IProgress<GenerationProgress> VoiceProgress(CancellationToken token) =>
        new Progress<GenerationProgress>(update =>
        {
            if (operationCancellation?.Token == token && !token.IsCancellationRequested && update.Fraction < 1)
                SetStatus(update.ToString());
        });

    private void SetStatus(string text)
    {
        if (VoiceStatus.Text == text)
            return;
        VoiceStatus.Text = text;
        if (ComposerMode is not null)
            ComposerVoiceChanged?.Invoke();
        if (UIElementAutomationPeer.FromElement(VoiceStatus) is { } peer)
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static bool IsVoiceError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
            or InvalidDataException or TimeoutException or Win32Exception or COMException or RuntimeBinderException;

    [GeneratedRegex(@"^\[\d{2}:\d{2}:\d{2}\.\d{3} – \d{2}:\d{2}:\d{2}\.\d{3}\][ \t]*", RegexOptions.Multiline)]
    private static partial Regex TimestampPrefix();
}




