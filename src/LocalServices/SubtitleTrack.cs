using System.Globalization;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record SubtitleCue(long Start, long End, string Text)
{
    internal static string Timestamp(long milliseconds) => string.Create(CultureInfo.InvariantCulture,
        $"{milliseconds / 3_600_000:00}:{milliseconds / 60_000 % 60:00}:{milliseconds / 1000 % 60:00},{milliseconds % 1000:000}");
}

public sealed partial class SubtitleTrack
{
    public const int MaxTextLength = 2_000_000;

    public SubtitleTrack(IEnumerable<SubtitleCue> cues)
    {
        Cues = cues.OrderBy(cue => cue.Start).ToArray();
        if (Cues.Any(cue => cue.Start < 0 || cue.End <= cue.Start || string.IsNullOrWhiteSpace(cue.Text)))
            throw new InvalidDataException("Each caption needs text and an end time after its start.");
    }

    public IReadOnlyList<SubtitleCue> Cues { get; }

    public string ToSubRip() => string.Join("\r\n\r\n", Cues.Select((cue, index) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{index + 1}\r\n{SubtitleCue.Timestamp(cue.Start)} --> {SubtitleCue.Timestamp(cue.End)}\r\n{cue.Text.ReplaceLineEndings("\r\n")}"))) +
        (Cues.Count == 0 ? "" : "\r\n");

    public SubtitleTrack Shift(long milliseconds) => new(Cues
        .Where(cue => cue.End + milliseconds > 0)
        .Select(cue => cue with { Start = Math.Max(0, cue.Start + milliseconds), End = cue.End + milliseconds }));

    public static SubtitleTrack Parse(string text)
    {
        if (text.Length > MaxTextLength || text.Contains('\0'))
            throw new InvalidDataException("Choose a text subtitle file up to 2 million characters.");
        var blocks = CueBreak().Split(text.TrimStart('\uFEFF').ReplaceLineEndings("\n").Trim());
        var cues = new List<SubtitleCue>();
        foreach (var block in blocks)
        {
            if (block.Length == 0)
                continue;
            var lines = block.Split('\n');
            var timingLine = int.TryParse(lines[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _) ? 1 : 0;
            if (lines.Length <= timingLine + 1 || Timing().Match(lines[timingLine]) is not { Success: true } match)
                throw new InvalidDataException($"Caption {cues.Count + 1} needs an SRT time range and text.");
            var start = ParseTimestamp(match.Groups[1].Value);
            var end = ParseTimestamp(match.Groups[2].Value);
            var caption = string.Join("\n", lines.Skip(timingLine + 1)).Trim();
            if (end <= start || caption.Length == 0)
                throw new InvalidDataException($"Caption {cues.Count + 1} needs text and an end time after its start.");
            cues.Add(new(start, end, caption));
        }
        return new(cues);
    }

    private static long ParseTimestamp(string value)
    {
        var parts = value.Split(':', ',', '.');
        long Part(int index) => long.Parse(parts[index], CultureInfo.InvariantCulture);
        return Part(0) * 3_600_000 + Part(1) * 60_000 + Part(2) * 1000 + Part(3);
    }

    [GeneratedRegex(@"\n[\t ]*\n(?:[\t ]*\n)*")]
    private static partial Regex CueBreak();

    [GeneratedRegex(@"^\s*([0-9]{1,7}:[0-5][0-9]:[0-5][0-9][,.][0-9]{3})\s*-->\s*([0-9]{1,7}:[0-5][0-9]:[0-5][0-9][,.][0-9]{3})(?:\s+.*)?$")]
    private static partial Regex Timing();
}

