using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Arcanum.LocalServices;

namespace Arcanum.Desktop;

public partial class VoiceMediaView
{
    private FrameworkElement CreateDeviceSettings()
    {
        var panel = new StackPanel { Margin = new Thickness(16), MaxWidth = 690, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        panel.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        panel.Children.Add(new TextBlock { Text = "Devices", FontSize = 22, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12) });
        AddChoice("Microphone", microphoneChoice);
        AddChoice("Speaker", speakerChoice);
        AddChoice("Windows voice", voiceChoice);
        AddChoice("Transcription language", languageChoice);

        var buttons = new WrapPanel { Margin = new Thickness(0, 3, 0, 7) };
        var choose = new System.Windows.Controls.Button { Content = "Select speech pack…", Margin = new Thickness(0, 0, 7, 7) };
        choose.Click += (_, _) => SelectSpeechPack();
        buttons.Children.Add(choose);
        var useDefault = new System.Windows.Controls.Button { Content = "Use default speech pack", Margin = new Thickness(0, 0, 7, 7) };
        useDefault.Click += (_, _) => UpdateSettings(settings with { PackPath = null });
        buttons.Children.Add(useDefault);
        var refresh = new System.Windows.Controls.Button { Content = "Refresh devices", Margin = new Thickness(0, 0, 7, 7) };
        refresh.Click += (_, _) => RefreshDeviceLists();
        buttons.Children.Add(refresh);
        panel.Children.Add(buttons);
        AutomationProperties.SetLiveSetting(settingsStatus, AutomationLiveSetting.Polite);
        settingsStatus.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        panel.Children.Add(settingsStatus);

        microphoneChoice.SelectionChanged += (_, _) =>
        {
            if (!updatingDeviceChoices && microphoneChoice.SelectedItem is DeviceChoice option)
                UpdateSettings(settings with { MicrophoneId = option.Id });
        };
        speakerChoice.SelectionChanged += (_, _) =>
        {
            if (!updatingDeviceChoices && speakerChoice.SelectedItem is DeviceChoice option)
                UpdateSettings(settings with { SpeakerId = option.Id });
        };
        voiceChoice.SelectionChanged += (_, _) =>
        {
            if (!updatingDeviceChoices && voiceChoice.SelectedItem is DeviceChoice option)
                UpdateSettings(settings with { VoiceId = option.Id });
        };
        languageChoice.SelectionChanged += (_, _) =>
        {
            if (!updatingDeviceChoices && languageChoice.SelectedItem is DeviceChoice { Id: { } language })
                UpdateSettings(settings with { Language = language });
        };

        var view = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        view.IsVisibleChanged += (_, change) =>
        {
            if (change.NewValue is true)
                RefreshDeviceLists();
        };
        return view;

        void AddChoice(string title, System.Windows.Controls.ComboBox box)
        {
            panel.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 4) });
            panel.Children.Add(box);
        }
    }

    private static System.Windows.Controls.ComboBox Choice(string name)
    {
        var box = new System.Windows.Controls.ComboBox
        {
            DisplayMemberPath = nameof(DeviceChoice.Label),
            MinWidth = 240,
            MaxWidth = 440,
            Margin = new Thickness(0, 0, 0, 11),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left
        };
        AutomationProperties.SetName(box, name);
        return box;
    }

    private void SelectSpeechPack()
    {
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"Select a verified Whisper {WhisperSpeechWorker.PackVersion} pack folder",
            Multiselect = false
        };
        if (picker.ShowDialog(System.Windows.Window.GetWindow(DeviceSettings)) != true)
            return;
        if (!File.Exists(Path.Combine(picker.FolderName, "whisper-cli.exe")))
        {
            settingsStatus.Text = "Select the pack folder containing whisper-cli.exe and its verified model files.";
            return;
        }
        UpdateSettings(settings with { PackPath = picker.FolderName });
    }

    private static string? MicrophoneKey(VoiceRecording.Microphone microphone) => microphone.Id == uint.MaxValue
        ? null : $"{microphone.Id}:{microphone.Label}";

    private void RefreshDeviceLists()
    {
        string? deviceError = null;
        updatingDeviceChoices = true;
        try
        {
            var availableMicrophones = VoiceRecording.GetMicrophones();
            var inputs = availableMicrophones
                .Select(microphone => new DeviceChoice(MicrophoneKey(microphone), microphone.Label));
            PopulateChoices(microphoneChoice, inputs, settings.MicrophoneId);
            if (availableMicrophones.Count == 0)
                deviceError = "Windows did not report a microphone.";

            using var voice = new WindowsVoice();
            var voices = voice.GetVoices();
            var outputs = voice.GetOutputs();
            var selectedVoice = PopulateVoiceChoices(voiceChoice, voices);
            PopulateChoices(speakerChoice, new[] { new DeviceChoice(null, "Windows default speaker") }
                .Concat(outputs.Select(item => new DeviceChoice(item.Id, item.Label))), settings.SpeakerId);
            if (voices.Count == 0)
                deviceError = "Windows did not report an installed desktop speech voice.";
            else if (selectedVoice.Unavailable)
                deviceError = "The saved Windows voice is unavailable. Choose an installed voice or Windows default voice.";
            else if (outputs.Count == 0)
                deviceError = "Windows did not report an available speaker.";
        }
        catch (Exception error) when (IsVoiceError(error))
        {
            deviceError = "Windows speech devices are unavailable. Check the installed desktop voices and output devices.";
        }
        finally
        {
            updatingDeviceChoices = false;
        }
        RefreshPackStatus(deviceError);
    }

    private void RefreshPackStatus(string? deviceError = null)
    {
        updatingDeviceChoices = true;
        try
        {
            var pack = ResolvePack(settings);
            var languages = Languages.Where(language => language.Id == "en" ||
                File.Exists(Path.Combine(pack, "ggml-base.bin")));
            PopulateChoices(languageChoice, languages, settings.Language);
            var status = File.Exists(Path.Combine(pack, "whisper-cli.exe")) && WhisperSpeechWorker.HasModel(pack, settings.Language)
                ? $"Whisper {WhisperSpeechWorker.PackVersion} speech pack found. Worker and model integrity are checked before transcription."
                : $"Whisper {WhisperSpeechWorker.PackVersion} speech pack required. Prepare the speech pack with scripts/Prepare-SpeechPack.ps1, or select an existing verified pack.";
            settingsStatus.Text = deviceError is null ? status : status + " " + deviceError;
        }
        finally
        {
            updatingDeviceChoices = false;
        }
    }

    private static void PopulateChoices(System.Windows.Controls.ComboBox box, IEnumerable<DeviceChoice> items, string? id)
    {
        var options = items.ToArray();
        box.ItemsSource = options;
        box.SelectedItem = options.FirstOrDefault(option => option.Id == id);
    }

    private string ResolvePack(SpeechSettings choice) => choice.PackPath ??
        (File.Exists(Path.Combine(userPack, "whisper-cli.exe")) ? userPack : bundledPack);

    private SpeechSettings ReadSettings()
    {
        try
        {
            if (File.Exists(settingsPath) && JsonSerializer.Deserialize<SpeechSettings>(File.ReadAllText(settingsPath)) is { } saved)
                return saved with
                {
                    Speed = SpeedChoices.Any(item => item.Value == saved.Speed) ? saved.Speed : 0,
                    Pitch = PitchChoices.Any(item => item.Value == saved.Pitch) ? saved.Pitch : 0
                };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.WriteLine("Voice device settings could not be read.");
        }
        return new SpeechSettings();
    }

    private bool UpdateSettings(SpeechSettings choice)
    {
        var pending = settingsPath + ".pending";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            File.WriteAllText(pending, JsonSerializer.Serialize(choice));
            File.Move(pending, settingsPath, overwrite: true);
            settings = choice;
            RefreshPackStatus();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            settingsStatus.Text = "Could not save voice device settings.";
            return false;
        }
    }

    private sealed record DeviceChoice(string? Id, string Label, bool Unavailable = false);
    private sealed record SpeechSettings(string? MicrophoneId = null, string? SpeakerId = null, string? VoiceId = null,
        string Language = "en", string? PackPath = null, int Speed = 0, int Pitch = 0, string? LocalVoiceId = null,
        Dictionary<string, VoiceTuning>? LocalVoiceTunings = null,
        ReplyVoice? CodeVoice = null, ReplyVoice? WorkVoice = null);

    private sealed record ReplyVoice(string? VoiceId = null, string? LocalVoiceId = null);
}



