using System.Globalization;
using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed class SpeechTranscript
{
    private readonly IReadOnlyList<Segment> segments;

    private SpeechTranscript(IReadOnlyList<Segment> segments) => this.segments = segments;

    public string PlainText => string.Join(" ", segments.Select(segment => segment.Text));

    public string TimestampedText => string.Join(Environment.NewLine,
        segments.Select(segment => $"[{FormattedTime(segment.Start)} – {FormattedTime(segment.End)}] {segment.Text}"));

    public string SubRip => new SubtitleTrack(segments.Where(segment => segment.End > segment.Start)
        .Select(segment => new SubtitleCue(segment.Start, segment.End, segment.Text))).ToSubRip();

    public static SpeechTranscript Parse(string output)
    {
        using var document = JsonDocument.Parse(output);
        var segments = new List<Segment>();
        foreach (var item in document.RootElement.GetProperty("transcription").EnumerateArray())
        {
            var offsets = item.GetProperty("offsets");
            var start = offsets.GetProperty("from").GetInt64();
            var end = offsets.GetProperty("to").GetInt64();
            var text = item.GetProperty("text").GetString()?.Trim();
            if (start >= 0 && end >= start && !string.IsNullOrEmpty(text) && text != "[BLANK_AUDIO]")
                segments.Add(new Segment(start, end, text));
        }
        return new SpeechTranscript(segments);
    }

    private static string FormattedTime(long milliseconds) => string.Create(CultureInfo.InvariantCulture,
        $"{milliseconds / 3_600_000:00}:{milliseconds / 60_000 % 60:00}:{milliseconds / 1000 % 60:00}.{milliseconds % 1000:000}");

    private sealed record Segment(long Start, long End, string Text);
}
