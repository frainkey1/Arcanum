using System.Globalization;
using System.IO;

namespace Arcanum.Desktop;

internal static class TypingLexicon
{
    private static readonly Lazy<Task<(string Word, long Count)[]>> Dictionary =
        new(() => Task.Run(LoadDictionary));

    internal static Task<(string Word, long Count)[]> Words => Dictionary.Value;

    private static (string Word, long Count)[] LoadDictionary()
    {
        using var stream = typeof(TypingLexicon).Assembly.GetManifestResourceStream("Arcanum.Typing.EnglishFrequency")
            ?? throw new InvalidOperationException("The English typing dictionary is missing.");
        using var reader = new StreamReader(stream);
        var words = new List<(string Word, long Count)>();
        while (reader.ReadLine() is { } line)
        {
            var split = line.IndexOf(' ');
            if (split > 0 && long.TryParse(line.AsSpan(split + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                words.Add((line[..split], count));
        }
        return words.OrderBy(entry => entry.Word, StringComparer.Ordinal).ToArray();
    }

    internal static IEnumerable<string> Complete((string Word, long Count)[] words, string token)
    {
        var prefix = token.ToLowerInvariant();
        var index = Array.BinarySearch(words, (prefix, 0L), WordComparer);
        if (index < 0)
            index = ~index;
        return words.Skip(index).TakeWhile(entry => entry.Word.StartsWith(prefix, StringComparison.Ordinal))
            .Where(entry => entry.Word.Length > token.Length)
            .OrderByDescending(entry => entry.Count)
            .Take(3)
            .Select(entry => MatchCase(token, entry.Word));
    }

    private static readonly IComparer<(string Word, long Count)> WordComparer =
        Comparer<(string Word, long Count)>.Create((left, right) => StringComparer.Ordinal.Compare(left.Word, right.Word));

    internal static string? Correct(string word)
    {
        var lower = word.ToLowerInvariant();
        if (word != lower && (word[0] != char.ToUpperInvariant(word[0]) || word[1..] != lower[1..]))
            return null;

        var replacement = lower switch
        {
            "abot" or "abuot" => "about",
            "accomodate" => "accommodate",
            "adn" => "and",
            "agian" => "again",
            "becasue" or "beacuse" => "because",
            "cna" => "can",
            "definately" or "definatly" => "definitely",
            "enviroment" => "environment",
            "exmaple" => "example",
            "freind" => "friend",
            "funciton" => "function",
            "happend" => "happened",
            "hte" or "teh" => "the",
            "immediatly" => "immediately",
            "langauge" => "language",
            "neccessary" or "necesary" => "necessary",
            "occured" => "occurred",
            "pacakge" => "package",
            "recieve" => "receive",
            "seperate" => "separate",
            "shoudl" or "shuld" => "should",
            "thier" => "their",
            "thsi" or "tihs" => "this",
            "tommorow" or "tomorow" => "tomorrow",
            "ture" => "true",
            "untill" => "until",
            "wierd" => "weird",
            "woudl" => "would",
            "youre" => "you're",
            _ => null
        };
        return replacement is null ? null : MatchCase(word, replacement);
    }

    private static string MatchCase(string token, string word) =>
        char.IsUpper(token[0]) ? char.ToUpperInvariant(word[0]) + word[1..] : word;
}
