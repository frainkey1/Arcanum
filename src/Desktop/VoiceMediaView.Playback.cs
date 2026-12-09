using System.Diagnostics;
using System.IO;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class VoiceMediaView
{
    private readonly LocalVoiceSynthesis localVoice;
    private WindowsVoice? player;
    private string? playbackFile;
    private CancellationTokenSource? renderingPlayback;
    private Task playbackRender = Task.CompletedTask;
    private Action<string>? previewStatus;
    private bool previewUsesWindowsFallback;

    internal bool IsPreviewing => previewStatus is not null;

    internal Task ToggleVoicePreviewAsync(Action<string> report, ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        if (IsPreviewing)
        {
            StopVoicePreview();
            return Task.CompletedTask;
        }
        if (recording is not null || operationCancellation is not null || ComposerMode is not null)
        {
            report("Finish the current voice activity before previewing.");
            return Task.CompletedTask;
        }
        return StartPlaybackAsync("Hello. This is how I will sound when I read your replies aloud.",
            CancellationToken.None, workspace, report);
    }

    internal void StopVoicePreview()
    {
        if (IsPreviewing)
            StopPlayback();
    }

    private Task StartPlaybackAsync(string text, CancellationToken token, ChatWorkspace workspace, Action<string>? preview = null)
    {
        StopPlayback();
        var previous = playbackRender;
        var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        renderingPlayback = request;
        previewStatus = preview;
        playbackRender = RenderAndPlayAsync(previous, text, PlaybackPreference(workspace), request);
        return playbackRender;
    }

    private async Task RenderAndPlayAsync(Task previous, string text, SpeechSettings preference, CancellationTokenSource request)
    {
        string? wave = null;
        try
        {
            await previous;
            request.Token.ThrowIfCancellationRequested();
            var preset = LocalVoiceSynthesis.Presets.FirstOrDefault(voice => voice.Id == preference.LocalVoiceId);
            var tuning = TuningFor(preference);
            if (preset is not null && localVoice.IsReady)
            {
                ReportPlaybackStatus("Preparing voice preview…", "Preparing spoken reply… Microphone off.");
                RefreshVoiceControls();
                try
                {
                    wave = await localVoice.GenerateAsync(text, preset.Speaker, tuning.Speed, tuning.Pitch, request.Token);
                }
                catch (Exception error) when (IsVoiceError(error))
                {
                    Trace.WriteLine($"Local speech synthesis could not finish ({error.GetType().Name}).");
                }
            }
            request.Token.ThrowIfCancellationRequested();

            var useWindowsFallback = preference.LocalVoiceId is not null && wave is null;
            var voice = new WindowsVoice();
            try
            {
                if (wave is not null)
                    voice.PlayWave(wave, preference.SpeakerId);
                else
                {
                    var voiceId = preference.VoiceId;
                    if (useWindowsFallback && voiceId is not null &&
                        !voice.GetVoices().Any(device => VoiceIdsMatch(voiceId, device.Id)))
                        voiceId = null;
                    voice.Play(text, voiceId, preference.SpeakerId, tuning.Speed, tuning.Pitch);
                }
            }
            catch
            {
                voice.Dispose();
                throw;
            }

            player = voice;
            playbackFile = wave;
            wave = null;
            previewUsesWindowsFallback = IsPreviewing && useWindowsFallback;
            timer.Start();
            ReportPlaybackStatus(useWindowsFallback ? "Playing preview with a Windows voice…" : "Playing preview…",
                useWindowsFallback ? "Local voice unavailable. Reading with Windows… Microphone off." :
                ComposerMode == ComposerVoiceMode.Conversation ? "Speaking… Microphone off." : "Reading aloud… Microphone off.");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception error) when (IsVoiceError(error))
        {
            if (ReferenceEquals(renderingPlayback, request))
            {
                if (IsPreviewing)
                    FinishPreview(error.Message);
                else
                {
                    SetStatus(error.Message);
                    FinishComposerMode();
                }
            }
        }
        finally
        {
            DeletePlaybackFile(wave);
            if (ReferenceEquals(renderingPlayback, request))
            {
                renderingPlayback = null;
                RefreshVoiceControls();
            }
            request.Dispose();
        }
    }

    private void ReportPlaybackStatus(string preview, string reply)
    {
        if (previewStatus is { } report)
            report(preview);
        else
            SetStatus(reply);
    }

    private void FinishPreview(string status)
    {
        var report = previewStatus;
        previewStatus = null;
        previewUsesWindowsFallback = false;
        report?.Invoke(status);
    }

    private void StopPlayback(string previewResult = "Preview stopped.")
    {
        renderingPlayback?.Cancel();
        FinishPreview(previewResult);
        if (player is not { } voice)
            return;

        try { voice.Stop(); }
        catch (Exception error) when (IsVoiceError(error)) { SetStatus(error.Message); }
        finally
        {
            voice.Dispose();
            player = null;
            DeletePlaybackFile(playbackFile);
            playbackFile = null;
            if (recording is null)
                timer.Stop();
            RefreshVoiceControls();
        }
    }

    private static void DeletePlaybackFile(string? path)
    {
        if (path is null)
            return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine("The generated speech preview file could not be removed.");
        }
    }
}
