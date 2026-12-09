using System.Net;
using System.Text;

namespace Arcanum.LocalServices;

public static partial class DocumentExtraction
{
    private static async Task ReadHtmlAsync(Stream stream, PassageCollector passages)
    {
        using var reader = new StreamReader(stream, SourceEncoding, detectEncodingFromByteOrderMarks: true);
        var html = await reader.ReadToEndAsync(passages.Token);
        var text = new StringBuilder();
        var position = 0;
        var block = 0;
        var hiddenDepth = 0;
        string? hiddenTag = null;
        string? heading = null;
        string? section = null;
        while (position < html.Length)
        {
            passages.Token.ThrowIfCancellationRequested();
            var start = html.IndexOf('<', position);
            if (start < 0) start = html.Length;
            if (hiddenDepth == 0 && start > position)
                AppendText(html[position..start]);
            if (start == html.Length) break;

            if (html.AsSpan(start).StartsWith("<!--"))
            {
                var end = html.IndexOf("-->", start + 4, StringComparison.Ordinal);
                position = end < 0 ? html.Length : end + 3;
                continue;
            }

            var nameStart = start + 1;
            var closing = nameStart < html.Length && html[nameStart] == '/';
            if (closing) nameStart++;
            var nameEnd = nameStart;
            while (nameEnd < html.Length && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] is '-' or ':')) nameEnd++;
            if (nameStart == nameEnd || !char.IsAsciiLetter(html[nameStart]))
            {
                if (nameStart < html.Length && html[nameStart] is '!' or '?')
                {
                    var end = FindTagEnd(html, nameStart + 1, passages.Token);
                    position = end < 0 ? html.Length : end + 1;
                }
                else
                {
                    if (hiddenDepth == 0) AppendText("<");
                    position = start + 1;
                }
                continue;
            }

            var tagEnd = FindTagEnd(html, nameEnd, passages.Token);
            if (tagEnd < 0) break;
            position = tagEnd + 1;
            var name = html[nameStart..nameEnd].ToLowerInvariant();
            if (!closing && name is "script" or "style" or "iframe" or "xmp")
            {
                position = SkipRawElement(html, position, name);
                continue;
            }

            if (hiddenDepth > 0)
            {
                if (name == hiddenTag) hiddenDepth += closing ? -1 : 1;
                continue;
            }

            var isVoid = name is "area" or "base" or "br" or "col" or "embed" or "hr" or "img" or "input"
                or "link" or "meta" or "param" or "source" or "track" or "wbr";
            if (!closing && (name is "head" or "template" or "noscript" or "svg" or "canvas" or "object"
                || HasHiddenAttribute(html.AsSpan(nameEnd, tagEnd - nameEnd))))
            {
                if (!isVoid)
                {
                    hiddenDepth = 1;
                    hiddenTag = name;
                }
                continue;
            }

            if (name is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
            {
                Flush();
                heading = closing ? null : name;
            }
            else if (name is "p" or "div" or "section" or "article" or "tr" or "li" or "br" or "hr"
                or "blockquote" or "pre" or "main" or "header" or "footer")
                Flush();
            else if (name is "td" or "th" && text.Length > 0)
                AppendText(" ");
        }
        Flush();

        void AppendText(string value)
        {
            foreach (var character in WebUtility.HtmlDecode(value))
            {
                if (text.Length > 0 && text.Length % 4_096 == 0)
                    passages.Token.ThrowIfCancellationRequested();
                if (!char.IsWhiteSpace(character))
                    text.Append(character);
                else if (text.Length > 0 && text[^1] != ' ')
                    text.Append(' ');
            }
        }

        void Flush()
        {
            var content = text.ToString().Trim();
            text.Clear();
            if (content.Length == 0) return;
            if (heading is not null)
                section = content[..Math.Min(200, content.Length)];
            block++;
            passages.Add(section is null ? $"HTML block {block}" : $"{section} · HTML block {block}", content);
        }
    }

    private static int FindTagEnd(string html, int position, CancellationToken token)
    {
        char quote = '\0';
        for (var index = position; index < html.Length; index++)
        {
            if ((index & 8191) == 0) token.ThrowIfCancellationRequested();
            var character = html[index];
            if (quote != '\0')
            {
                if (character == quote) quote = '\0';
            }
            else if (character == '>') return index;
            else if (character is '\'' or '"') quote = character;
        }
        return -1;
    }

    private static int SkipRawElement(string html, int position, string name)
    {
        var endTag = "</" + name;
        while (true)
        {
            var end = html.IndexOf(endTag, position, StringComparison.OrdinalIgnoreCase);
            if (end < 0) return html.Length;
            position = end + endTag.Length;
            if (position < html.Length && (html[position] == '>' || char.IsWhiteSpace(html[position])))
                return end;
        }
    }

    private static bool HasHiddenAttribute(ReadOnlySpan<char> attributes)
    {
        while (!(attributes = attributes.TrimStart()).IsEmpty)
        {
            var nameLength = 0;
            while (nameLength < attributes.Length && !char.IsWhiteSpace(attributes[nameLength])
                && attributes[nameLength] is not '=' and not '/') nameLength++;
            if (nameLength == 0)
            {
                attributes = attributes[1..];
                continue;
            }
            var name = attributes[..nameLength];
            attributes = attributes[nameLength..].TrimStart();
            if (name.Equals("hidden", StringComparison.OrdinalIgnoreCase)) return true;
            if (attributes.IsEmpty || attributes[0] != '=') continue;
            attributes = attributes[1..].TrimStart();
            if (attributes.IsEmpty) break;

            var quoted = attributes[0] is '\'' or '"';
            var valueLength = quoted ? attributes[1..].IndexOf(attributes[0]) : attributes.IndexOfAny(" \t\n\r");
            if (valueLength < 0) valueLength = attributes.Length - (quoted ? 1 : 0);
            var value = quoted ? attributes.Slice(1, valueLength) : attributes[..valueLength];
            if (name.Equals("aria-hidden", StringComparison.OrdinalIgnoreCase) && value.Equals("true", StringComparison.OrdinalIgnoreCase))
                return true;
            attributes = attributes[Math.Min(attributes.Length, valueLength + (quoted ? 2 : 0))..];
        }
        return false;
    }
}
