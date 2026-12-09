using System.Xml.Linq;
using Arcanum.Desktop;

internal static class WindowsVoiceChecks
{
    internal static void Run()
    {
        const string text = "A <pitch absmiddle=\"10\">tag</pitch> & an emoji 😀.";
        var neutral = WindowsVoice.CreatePlaybackPayload(text, 0);
        if (neutral.IsXml || neutral.Text != text)
            throw new InvalidOperationException("Neutral pitch should pass unmodified plain text to Windows.");

        foreach (var pitch in new[] { -6, 6 })
        {
            var adjusted = WindowsVoice.CreatePlaybackPayload(text + "\u000C", pitch);
            if (!adjusted.IsXml)
                throw new InvalidOperationException("Adjusted pitch needs SAPI synthesis markup.");
            var markup = XElement.Parse(adjusted.Text);
            if (markup.Name != "pitch" || (int?)markup.Attribute("absmiddle") != pitch ||
                markup.HasElements || markup.Value != text + " ")
                throw new InvalidOperationException("Only the app's pitch adjustment should be interpreted as markup.");
        }
    }
}
