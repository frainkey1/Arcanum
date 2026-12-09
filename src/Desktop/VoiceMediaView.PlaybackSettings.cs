using System.Windows.Controls;
using Arcanum.Core;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class VoiceMediaView
{
    private static readonly PlaybackChoice[] SpeedChoices =
    [
        new(-6, "Very slow"), new(-3, "Slower"), new(0, "Normal"), new(3, "Faster"), new(6, "Very fast")
    ];

    private static readonly PlaybackChoice[] PitchChoices =
    [
        new(-6, "Very low"), new(-3, "Lower"), new(0, "Natural"), new(3, "Higher"), new(6, "Very high")
    ];

    private bool updatingPlaybackChoices;
    private string? playbackDeviceStatus;

    internal void LoadComposerPlaybackSettings(ComboBox voiceBox, ComboBox speedBox, ComboBox pitchBox, TextBlock status,
        ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        IReadOnlyList<WindowsVoice.Device> voices = [];
        try
        {
            using var speech = new WindowsVoice();
            voices = speech.GetVoices();
            playbackDeviceStatus = voices.Count == 0 ? "Windows did not report an installed desktop speech voice." : null;
        }
        catch (Exception error) when (IsVoiceError(error))
        {
            playbackDeviceStatus = "Windows speech voices are unavailable.";
        }

        updatingPlaybackChoices = true;
        try
        {
            var preference = PlaybackPreference(workspace);
            var voice = PopulateComposerVoices(voiceBox, voices, preference);
            speedBox.ItemsSource = SpeedChoices;
            pitchBox.ItemsSource = PitchChoices;
            ShowPlaybackTuning(speedBox, pitchBox, preference);
            ShowPlaybackDeviceStatus(status, voice);
        }
        finally
        {
            updatingPlaybackChoices = false;
        }
    }

    internal bool SaveComposerPlaybackSettings(ComboBox voiceBox, ComboBox speedBox, ComboBox pitchBox, TextBlock status,
        ChatWorkspace workspace = ChatWorkspace.Chat)
    {
        if (updatingPlaybackChoices || voiceBox.SelectedItem is not ComposerVoiceChoice voice ||
            speedBox.SelectedValue is not int speed || pitchBox.SelectedValue is not int pitch)
            return false;

        var current = PlaybackPreference(workspace);
        var requestedVoice = new ReplyVoice(voice.Windows is { } windows ? windows.Id : current.VoiceId, voice.Local?.Id);
        SpeechSettings choice;
        if (requestedVoice == new ReplyVoice(current.VoiceId, current.LocalVoiceId))
        {
            var requested = new VoiceTuning(speed, pitch);
            if (requested == TuningFor(current))
                return false;
            choice = StorePlaybackTuning(settings, current.LocalVoiceId, requested);
        }
        else
        {
            choice = workspace switch
            {
                ChatWorkspace.Code => settings with { CodeVoice = requestedVoice },
                ChatWorkspace.Work => settings with { WorkVoice = requestedVoice },
                _ => settings with { VoiceId = requestedVoice.VoiceId, LocalVoiceId = requestedVoice.LocalVoiceId }
            };
        }

        var saved = UpdateSettings(choice);
        updatingPlaybackChoices = true;
        try
        {
            var preference = PlaybackPreference(workspace);
            if (!saved)
                voiceBox.SelectedItem = CurrentComposerVoice(voiceBox.Items.OfType<ComposerVoiceChoice>(), preference);
            ShowPlaybackTuning(speedBox, pitchBox, preference);
            if (saved)
                ShowPlaybackDeviceStatus(status, voice);
            else
                status.Text = "Speech settings could not be saved.";
        }
        finally
        {
            updatingPlaybackChoices = false;
        }
        return saved;
    }

    private SpeechSettings PlaybackPreference(ChatWorkspace workspace)
    {
        var voice = workspace switch
        {
            ChatWorkspace.Code => settings.CodeVoice ?? new ReplyVoice(settings.VoiceId,
                settings.LocalVoiceId == "adrian" ? "marcus" : "adrian"),
            ChatWorkspace.Work => settings.WorkVoice ?? new ReplyVoice(settings.VoiceId,
                settings.LocalVoiceId == "naomi" ? "eleanor" : "naomi"),
            _ => null
        };
        return voice is null ? settings : settings with { VoiceId = voice.VoiceId, LocalVoiceId = voice.LocalVoiceId };
    }

    private static void ShowPlaybackTuning(ComboBox speedBox, ComboBox pitchBox, SpeechSettings preference)
    {
        var tuning = TuningFor(preference);
        speedBox.SelectedValue = tuning.Speed;
        pitchBox.SelectedValue = tuning.Pitch;
    }

    private static VoiceTuning TuningFor(SpeechSettings preference)
    {
        if (preference.LocalVoiceId is not { } id)
            return new VoiceTuning(preference.Speed, preference.Pitch);
        if (preference.LocalVoiceTunings?.GetValueOrDefault(id) is not { } saved)
            return new VoiceTuning();
        return new VoiceTuning(
            SpeedChoices.Any(item => item.Value == saved.Speed) ? saved.Speed : 0,
            PitchChoices.Any(item => item.Value == saved.Pitch) ? saved.Pitch : 0);
    }

    private static SpeechSettings StorePlaybackTuning(SpeechSettings preference, string? id, VoiceTuning tuning)
    {
        if (id is null)
            return preference with { Speed = tuning.Speed, Pitch = tuning.Pitch };

        var overrides = preference.LocalVoiceTunings is { } existing
            ? new Dictionary<string, VoiceTuning>(existing) : [];
        if (tuning is { Speed: 0, Pitch: 0 })
            overrides.Remove(id);
        else
            overrides[id] = tuning;
        return preference with { LocalVoiceTunings = overrides };
    }

    private DeviceChoice PopulateVoiceChoices(ComboBox box, IReadOnlyList<WindowsVoice.Device> voices)
    {
        var (choices, selected) = WindowsVoiceChoices(voices, settings.VoiceId);
        box.ItemsSource = choices;
        box.SelectedItem = selected;
        return selected;
    }

    private static (List<DeviceChoice> Choices, DeviceChoice Selected) WindowsVoiceChoices(
        IReadOnlyList<WindowsVoice.Device> voices, string? voiceId)
    {
        var choices = new List<DeviceChoice> { new(null, "Windows default voice") };
        choices.AddRange(voices.Select(voice => new DeviceChoice(voice.Id, voice.Label)));
        var selected = choices.FirstOrDefault(choice => VoiceIdsMatch(choice.Id, voiceId));
        if (selected is null)
        {
            selected = new DeviceChoice(voiceId, "Previously selected voice (unavailable)", Unavailable: true);
            choices.Add(selected);
        }
        return (choices, selected);
    }

    private static ComposerVoiceChoice PopulateComposerVoices(ComboBox box, IReadOnlyList<WindowsVoice.Device> voices,
        SpeechSettings preference)
    {
        var (windows, _) = WindowsVoiceChoices(voices, preference.VoiceId);
        var choices = LocalVoiceSynthesis.Presets
            .Select(voice => new ComposerVoiceChoice(voice.Label, Local: voice))
            .Concat(windows.Select(voice => new ComposerVoiceChoice(voice.Label, Windows: voice)))
            .ToArray();
        var selected = CurrentComposerVoice(choices, preference);
        box.ItemsSource = choices;
        box.SelectedItem = selected;
        return selected;
    }

    private static ComposerVoiceChoice CurrentComposerVoice(IEnumerable<ComposerVoiceChoice> choices, SpeechSettings preference) =>
        choices.FirstOrDefault(item => item.Local is { } local && local.Id == preference.LocalVoiceId)
        ?? choices.First(item => item.Windows is { } windows && VoiceIdsMatch(windows.Id, preference.VoiceId));

    private void ShowPlaybackDeviceStatus(TextBlock status, ComposerVoiceChoice voice)
    {
        if (voice.Local is not null)
            status.Text = localVoice.IsReady ? "" : "The local voice pack is unavailable. Spoken replies will use a Windows voice.";
        else
            status.Text = playbackDeviceStatus ?? (voice.Windows?.Unavailable == true
                ? "The saved Windows voice is unavailable. Choose an installed voice or Windows default voice." : "");
    }

    private static bool VoiceIdsMatch(string? stored, string? installed) =>
        string.Equals(stored, installed, StringComparison.OrdinalIgnoreCase);

    private sealed record PlaybackChoice(int Value, string Label);
    private sealed record VoiceTuning(int Speed = 0, int Pitch = 0);
    private sealed record ComposerVoiceChoice(string Label, DeviceChoice? Windows = null, LocalVoicePreset? Local = null);
}
