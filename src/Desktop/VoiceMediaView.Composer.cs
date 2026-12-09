namespace Arcanum.Desktop;

internal enum ComposerVoiceMode { Dictation, Conversation }

public partial class VoiceMediaView
{
    internal ComposerVoiceMode? ComposerMode { get; private set; }
    internal bool ComposerMuted { get; private set; }
    internal bool IsCapturing => recording is not null;
    internal bool IsSpeaking => player is not null || renderingPlayback is { IsCancellationRequested: false };
    internal string StatusText => VoiceStatus.Text;
    internal event Action? ComposerVoiceChanged;

    internal async Task ToggleDictationAsync()
    {
        if (ComposerMode == ComposerVoiceMode.Dictation && IsCapturing)
            await FinishRecordingAsync();
        else
            StartComposerVoice(ComposerVoiceMode.Dictation);
    }

    internal void StartComposerVoice(ComposerVoiceMode mode)
    {
        if (ComposerMode is not null || recording is not null || operationCancellation is not null)
            return;

        ComposerMode = mode;
        ComposerMuted = false;
        StartRecording();
        if (!IsCapturing)
            FinishComposerMode();
    }

    internal void ToggleComposerMute()
    {
        if (ComposerMode != ComposerVoiceMode.Conversation)
            return;

        ComposerMuted = !ComposerMuted;
        if (ComposerMuted && IsCapturing)
        {
            CancelRecording();
            SetStatus("Muted. Microphone off.");
        }
        else if (!ComposerMuted)
            ResumeComposerListening();
        ComposerVoiceChanged?.Invoke();
    }

    internal void InterruptComposerPlayback()
    {
        if (ComposerMode != ComposerVoiceMode.Conversation || !IsSpeaking)
            return;
        StopPlayback();
        ResumeComposerListening();
    }

    private void ResumeComposerListening()
    {
        if (ComposerMode != ComposerVoiceMode.Conversation || IsCapturing || IsSpeaking || operationCancellation is not null)
            return;
        if (ComposerMuted)
        {
            SetStatus("Muted. Microphone off.");
            return;
        }
        StartRecording();
        if (!IsCapturing)
            FinishComposerMode();
    }

    private void FinishComposerMode()
    {
        if (ComposerMode is null)
            return;
        ComposerMode = null;
        ComposerMuted = false;
        ComposerVoiceChanged?.Invoke();
    }
}

