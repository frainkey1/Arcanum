using System.Text;
using System.Text.RegularExpressions;

namespace Arcanum.Desktop;

internal static class ModelNickname
{
    private static readonly string[] BlockedWords =
    [
        "ass", "arsehole", "asshole", "bastard", "bitch", "bitches", "bullshit", "cock", "cocksucker",
        "cunt", "damn", "dick", "dickhead", "douchebag", "fag", "faggot", "fuck", "fucked", "fucker",
        "fuckers", "fucking", "fucks", "goddamn", "kike", "motherfucker", "motherfucking", "nigga",
        "nigger", "piss", "prick", "pussy", "retard", "shit", "shits", "shitty", "slut", "spic",
        "tranny", "twat", "wanker", "whore"
    ];

    private static readonly Regex Profanity = new(
        @"(?<![\p{L}\p{N}])(?:" + string.Join("|", BlockedWords.Select(word => string.Join(@"[\W_]*", word.ToCharArray()))) +
        @"|f\*+ck|sh\*+t|b\*+tch)(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MarksAndFormatting = new(@"[\p{M}\p{Cf}]");

    internal static string? ValidationError(string name)
    {
        if (name.Length > 100)
            return "Use 100 characters or fewer for the nickname.";
        if (name.Any(character => char.IsControl(character) || character is '\u2028' or '\u2029'))
            return "Use a single line for the nickname.";

        string normalized;
        try
        {
            normalized = MarksAndFormatting.Replace(name.Normalize(NormalizationForm.FormKD), "");
        }
        catch (ArgumentException)
        {
            return "The nickname contains invalid characters.";
        }

        if (Profanity.IsMatch(normalized) || Profanity.IsMatch(new string(normalized.Select(DecodeSubstitution).ToArray())))
            return "Choose a nickname without profanity.";
        return null;
    }

    private static char DecodeSubstitution(char character) => character switch
    {
        '0' => 'o',
        '1' or '!' or '|' => 'i',
        '3' => 'e',
        '4' or '@' => 'a',
        '5' or '$' => 's',
        '7' or '+' => 't',
        _ => character
    };
}

