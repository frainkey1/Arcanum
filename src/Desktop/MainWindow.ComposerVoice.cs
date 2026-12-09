using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class MainWindow
{
    private VoiceMediaView GetVoiceMedia()
    {
        if (voiceMedia is not null)
            return voiceMedia;
        voiceMedia = new VoiceMediaView(DataDirectory, AppendMediaDraft, SendVoiceTurnAsync,
            token => ReserveMediaRuntimeAsync(token, keepChatModel: voiceMedia?.ComposerMode is not null),
            new LocalVoiceSynthesis(runtimeRoot))
        {
            MicrophoneAllowed = () => projectPermissions.IsEnabled(ProjectCapability.Microphone),
            CurrentChatWorkspace = () => chatWorkspace
        };
        voiceMedia.ComposerVoiceChanged += UpdateComposerVoice;
        return voiceMedia;
    }

    private void OpenComposerSpeechSettings()
    {
        if (ComposerVoiceWorkspace.SelectedIndex == (int)chatWorkspace)
            LoadComposerSpeechSettings();
        else
            ComposerVoiceWorkspace.SelectedIndex = (int)chatWorkspace;
    }

    private ChatWorkspace SelectedVoiceWorkspace => (ChatWorkspace)ComposerVoiceWorkspace.SelectedIndex;

    private void LoadComposerSpeechSettings() =>
        GetVoiceMedia().LoadComposerPlaybackSettings(ComposerVoiceChoice, ComposerSpeechSpeed,
            ComposerSpeechPitch, ComposerSpeechSettingsStatus, SelectedVoiceWorkspace);

    private void ComposerVoiceWorkspace_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ComposerSpeechSettingsStatus is null || ComposerVoiceWorkspace is not { SelectedIndex: >= 0 })
            return;

        voiceMedia?.StopVoicePreview();
        ComposerVoicePreviewStatus.Text = "";
        LoadComposerSpeechSettings();
    }

    private void ComposerSpeechSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (voiceMedia?.SaveComposerPlaybackSettings(ComposerVoiceChoice, ComposerSpeechSpeed,
                ComposerSpeechPitch, ComposerSpeechSettingsStatus, SelectedVoiceWorkspace) == true)
        {
            voiceMedia.StopVoicePreview();
            ComposerVoicePreviewStatus.Text = "";
        }
    }

    private async void ComposerVoicePreview_Click(object sender, RoutedEventArgs e)
    {
        var speech = GetVoiceMedia();
        await speech.ToggleVoicePreviewAsync(status =>
        {
            ComposerVoicePreview.Content = speech.IsPreviewing ? "Stop preview" : "Preview voice";
            ComposerVoicePreviewStatus.Text = status;
        }, SelectedVoiceWorkspace);
    }

    private async void Dictate_Click(object sender, RoutedEventArgs e) => await ToggleDictationAsync();

    private async Task ToggleDictationAsync()
    {
        if (!DictateButton.IsEnabled)
            return;
        InitializeMedia();
        await voiceMedia!.ToggleDictationAsync();
    }

    private void VoiceChat_Click(object sender, RoutedEventArgs e)
    {
        if (!VoiceChatButton.IsEnabled)
            return;
        InitializeMedia();
        if (voiceMedia!.ComposerMode == ComposerVoiceMode.Conversation)
        {
            voiceMedia.StopCurrentActivity();
            return;
        }
        if (!ModelReady && !CanLoadTextModel)
        {
            ComposerVoiceStatus.Text = "Choose a local chat model to start voice chat.";
            ComposerVoiceRow.Visibility = Visibility.Visible;
            return;
        }
        voiceMedia.StartComposerVoice(ComposerVoiceMode.Conversation);
    }

    private void MuteVoice_Click(object sender, RoutedEventArgs e) => voiceMedia?.ToggleComposerMute();

    private void InterruptVoice_Click(object sender, RoutedEventArgs e) => voiceMedia?.InterruptComposerPlayback();

    private void RefreshComposerVoice()
    {
        var mode = voiceMedia?.ComposerMode;
        var dictating = mode == ComposerVoiceMode.Dictation;
        var conversation = mode == ComposerVoiceMode.Conversation;
        var idle = cancellation is null && !LocalRuntimeBusy && !closing;
        DictateButton.IsEnabled = !IsTemporaryChat && (dictating ? voiceMedia!.IsCapturing : idle && !conversation);
        VoiceChatButton.IsEnabled = !IsTemporaryChat && (conversation || idle && !dictating);
        DictateIcon.Visibility = dictating ? Visibility.Collapsed : Visibility.Visible;
        DictateStopIcon.Visibility = dictating ? Visibility.Visible : Visibility.Collapsed;
        VoiceChatIcon.Visibility = conversation ? Visibility.Collapsed : Visibility.Visible;
        VoiceChatStopIcon.Visibility = conversation ? Visibility.Visible : Visibility.Collapsed;
        VoiceMuteButton.Visibility = conversation ? Visibility.Visible : Visibility.Collapsed;
        VoiceMuteButton.Content = voiceMedia?.ComposerMuted == true ? "Unmute" : "Mute";
        VoiceInterruptButton.Visibility = conversation && voiceMedia!.IsSpeaking && !voiceMedia.ComposerMuted
            ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(DictateButton, dictating ? "Finish dictation" : "Dictate");
        AutomationProperties.SetName(VoiceChatButton, conversation ? "End voice chat" : "Start voice chat");
        DictateButton.ToolTip = dictating ? "Finish dictation (Ctrl+Shift+D)" : "Dictate (Ctrl+Shift+D)";
        VoiceChatButton.ToolTip = conversation ? "End voice chat" : "Start voice chat";
    }

    private void UpdateComposerVoice()
    {
        var status = voiceMedia!.StatusText;
        ComposerVoiceStatus.Text = status;
        ComposerVoiceRow.Visibility = status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshComposerVoice();
    }
}

