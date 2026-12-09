using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Arcanum.Desktop;

internal sealed class WindowsVoice : IDisposable
{
    private const int Async = 1;
    private const int PurgeBeforeSpeak = 2;
    private const int SpeechMarkup = 8;
    private const int PlainText = 16;
    private const int OpenForRead = 0;
    private const int NoMoreItems = unchecked((int)0x80045039);
    private const string VoiceRegistryKey = @"SOFTWARE\Microsoft\Speech\Voices\Tokens";
    private readonly dynamic synthesizer;
    private object? waveStream;

    internal WindowsVoice() => synthesizer = CreateSapiObject("SAPI.SpVoice");

    internal sealed record Device(string Id, string Label);

    internal IReadOnlyList<Device> GetVoices()
    {
        try { return List(synthesizer.GetVoices("", "")); }
        catch (COMException error) when (error.HResult == NoMoreItems)
        {
            return RegisteredVoices(Registry.CurrentUser, "HKEY_CURRENT_USER")
                .Concat(RegisteredVoices(Registry.LocalMachine, "HKEY_LOCAL_MACHINE")).ToArray();
        }
    }

    internal IReadOnlyList<Device> GetOutputs()
    {
        try { return List(synthesizer.GetAudioOutputs("", "")); }
        catch (COMException error) when (error.HResult == NoMoreItems) { return []; }
    }

    internal void Play(string text, string? voiceId, string? outputId, int speed, int pitch)
    {
        object? voice = null;
        try
        {
            if (voiceId is not null)
            {
                if (!GetVoices().Any(device => device.Id.Equals(voiceId, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("The selected Windows voice is unavailable. Choose a voice in Settings → Composer.");
                voice = CreateSapiObject("SAPI.SpObjectToken");
                ((dynamic)voice).SetId(voiceId, "", false);
                synthesizer.Voice = voice;
            }

            SelectOutput(outputId);
            synthesizer.Rate = Math.Clamp(speed, -10, 10);
            var payload = CreatePlaybackPayload(text, pitch);
            synthesizer.Speak(payload.Text, Async | PurgeBeforeSpeak | (payload.IsXml ? SpeechMarkup : PlainText));
        }
        catch (COMException error)
        {
            throw new InvalidOperationException(
                "Windows could not play speech. Check the installed voice and speaker in Settings → Devices.", error);
        }
        finally
        {
            Release(voice);
        }
    }

    internal void PlayWave(string path, string? outputId)
    {
        object? stream = null;
        try
        {
            SelectOutput(outputId);
            stream = CreateSapiObject("SAPI.SpFileStream");
            ((dynamic)stream).Open(path, OpenForRead, false);
            synthesizer.SpeakStream(stream, Async | PurgeBeforeSpeak);
            waveStream = stream;
            stream = null;
        }
        catch (COMException error)
        {
            throw new InvalidOperationException(
                "Windows could not play the generated speech. Check the speaker in Settings → Devices.", error);
        }
        finally
        {
            Release(stream);
        }
    }

    private void SelectOutput(string? id)
    {
        if (id is null)
            return;

        object output = FindOutput(synthesizer.GetAudioOutputs("", ""), id);
        try { synthesizer.AudioOutput = output; }
        finally { Release(output); }
    }

    internal static (string Text, bool IsXml) CreatePlaybackPayload(string text, int pitch)
    {
        if (pitch == 0)
            return (text, false);

        // Only the generated pitch tag is markup. Reply text can contain XML characters or arbitrary control codes.
        var speechText = new StringBuilder(text.Length);
        Span<char> buffer = stackalloc char[2];
        foreach (var character in text.EnumerateRunes())
        {
            if (character.IsBmp && !XmlConvert.IsXmlChar((char)character.Value))
                speechText.Append(' ');
            else
                speechText.Append(buffer[..character.EncodeToUtf16(buffer)]);
        }
        var markup = new XElement("pitch", new XAttribute("absmiddle", Math.Clamp(pitch, -10, 10)), speechText.ToString());
        return (markup.ToString(SaveOptions.DisableFormatting), true);
    }

    internal bool Finished => synthesizer.WaitUntilDone(0);
    internal void Stop() => synthesizer.Speak("", Async | PurgeBeforeSpeak | PlainText);
    public void Dispose()
    {
        Release(synthesizer);
        Release(waveStream);
        waveStream = null;
    }

    private static object CreateSapiObject(string progId)
    {
        var type = Type.GetTypeFromProgID(progId)
            ?? throw new InvalidOperationException("Install a local Windows speech voice to enable playback.");
        return Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Windows speech playback is unavailable.");
    }

    private static IEnumerable<Device> RegisteredVoices(RegistryKey hive, string hiveId)
    {
        using var key = hive.OpenSubKey(VoiceRegistryKey);
        if (key is null)
            yield break;
        foreach (var name in key.GetSubKeyNames())
        {
            using var voice = key.OpenSubKey(name);
            if (voice?.GetValue("") is string label)
                yield return new Device($@"{hiveId}\{VoiceRegistryKey}\{name}", label);
        }
    }

    private static List<Device> List(dynamic tokens)
    {
        try
        {
            var devices = new List<Device>();
            for (var index = 0; index < (int)tokens.Count; index++)
            {
                dynamic token = tokens.Item(index);
                try { devices.Add(new Device((string)token.Id, (string)token.GetDescription(0))); }
                finally { Release(token); }
            }
            return devices;
        }
        finally { Release(tokens); }
    }

    private static object FindOutput(dynamic tokens, string id)
    {
        try
        {
            for (var index = 0; index < (int)tokens.Count; index++)
            {
                dynamic token = tokens.Item(index);
                if ((string)token.Id == id)
                    return token;
                Release(token);
            }
            throw new InvalidOperationException("The selected speaker is unavailable. Choose a device in Settings → Devices.");
        }
        finally { Release(tokens); }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }
}
