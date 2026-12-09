using System.Text.RegularExpressions;

namespace Arcanum.Desktop;

internal static partial class ChatImagePrompt
{
    internal static string? Read(string text)
    {
        var match = Request().Match(text.Trim());
        return match.Success ? match.Groups["prompt"].Value.Trim() : null;
    }

    internal static string? ReadVariation(string text)
    {
        var match = Variation().Match(text.Trim());
        return match.Success ? match.Groups["changes"].Value.Trim(' ', '.', '?', '!') : null;
    }

    internal static (string Subject, string Changes)? ReadNamedColorVariation(string text)
    {
        var match = NamedColorVariation().Match(text.Trim());
        return match.Success ? (match.Groups["subject"].Value.Trim(), "in " + match.Groups["color"].Value) : null;
    }

    internal static bool DescribesSubject(string description, string subject) =>
        subject.ToLowerInvariant() is "image" or "picture" or "photo" or "illustration" ||
        Regex.IsMatch(description, @"(?<![\p{L}\p{N}])" + Regex.Escape(subject).Replace(@"\ ", @"\s+") +
            @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(
        @"^(?:(?:try (?:that|it) again|try again)[,\s:–—-]+)?(?:(?:can|could|would|will) you\s+)?(?:please\s+)?" +
        @"(?:generate|create|make|render|draw|paint|redo|regenerate)\s+(?:me\s+)?(?:the|that|this|same)\s+" +
        @"(?<subject>[\p{L}\p{N}][\p{L}\p{N}\s'-]{0,95}?)\s+(?:in|to)\s+(?<color>" + Colors +
        @")(?:\s*,?\s+please)?[?.!]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedColorVariation();

    [GeneratedRegex(
        @"^(?:(?:can|could|would|will) you\s+)?(?:please\s+)?(?:" +
        @"(?:(?:generate|create|make|render|draw|produce|give)\s+(?:(?:me|us)\s+)?)?" +
        @"(?:one more|another one|another version|a new version)(?:\s+(?:(?:but|this time)\s+(?<changes>[^?]+)|(?<changes>(?:in|with|at|as|using|without)\s+[^?]+)))?" +
        @"|(?:make it|change it)\s+(?<changes>(?:in|to)\s+(?:" + Colors + @")))[?.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Variation();

    internal static string ApplyVariation(string original, string changes)
    {
        if (SimpleColorChange().Match(changes) is { Success: true } change)
        {
            var color = change.Groups["color"].Value;
            if (LeadingSubjectColor().Match(original) is { Success: true } existing)
            {
                var previous = existing.Groups["color"];
                original = original.Remove(previous.Index, previous.Length).Insert(previous.Index, color);
            }
            return $"Render the main subject in {color}. Keep the same subject and setting: {original}";
        }
        return $"New rendition {changes}. Keep the same subject and setting: {original}";
    }

    private const string Colors = "red|orange|yellow|green|blue|purple|pink|black|white|gr[ae]y|brown|teal|cyan|indigo|violet|gold|silver";

    [GeneratedRegex(@"^(?:in|to)\s+(?<color>" + Colors + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SimpleColorChange();

    [GeneratedRegex(@"^(?:(?:an?|the)\s+)?(?:(?:image|picture|photo|illustration|painting|drawing)\s+of\s+(?:(?:an?|the)\s+)?)?(?<color>" +
        Colors + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LeadingSubjectColor();

    // Match direct requests at the start of a turn so questions and quoted examples stay in text chat.
    [GeneratedRegex(
        @"^(?:/image(?:\s+|$)(?<prompt>[\s\S]*)|(?:(?:can|could|would|will) you\s+)?(?:please\s+)?(?:" +
        @"(?:generate|create|make|render|design|produce)\s+(?:(?:me|us)\s+)?(?<prompt>(?:(?:an?|the|another|one)\s+)?" +
        @"(?:(?:new|original|digital|oil|watercolor|photorealistic|realistic|cinematic|stylized|wide|square|3D)\s+){0,3}" +
        @"(?:image|picture|photo(?:graph)?|illustration|drawing|painting|artwork|poster|wallpaper|portrait|render|graphic)\b(?!\s+(?:frame|generation|editing|analysis|processing|caption(?:ing)?|album|prompt|pipeline|workflow|script|code|app|tool|model|comparison)\b)[\s\S]*)|" +
        @"(?:draw|paint|illustrate|sketch)\s+(?:(?:me|us)\s+)?(?!(?:(?:an?|the)\s+)?(?:conclusion|inference|distinction|parallel|comparison|attention|plan)\b|(?:(?:a|the)\s+)?picture\s+in\s+words\b|(?:how|up)\b)(?<prompt>[\s\S]+)))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Request();
}
