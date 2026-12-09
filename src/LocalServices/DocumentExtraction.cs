using System.Text;
using System.Text.Json;
using System.Xml;

namespace Arcanum.LocalServices;

public sealed record ExtractedPassage(string Locator, string Text);

public static partial class DocumentExtraction
{
    private const long MaxSourceBytes = 50L * 1024 * 1024;
    private const long MaxStructuredTextBytes = 10L * 1024 * 1024;
    private const int MaxPassageCharacters = 2_400;
    private const int MaxExtractedCharacters = 5_000_000;
    private const int MaxPassages = 15_000;
    private const int MaxOcrPages = 50;
    private static readonly Encoding SourceEncoding = new UTF8Encoding(false, true);

    public static Task<IReadOnlyList<ExtractedPassage>> ExtractAsync(string path, CancellationToken token) =>
        Task.Run(() => ExtractCoreAsync(path, token), token);

    private static async Task<IReadOnlyList<ExtractedPassage>> ExtractCoreAsync(string path, CancellationToken token)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxSourceBytes)
            throw new InvalidDataException("This source exceeds the 50 MiB limit.");
        if (stream.Length == 0)
            throw new InvalidDataException("This source is empty.");
        if (extension is ".html" or ".htm" or ".json" && stream.Length > MaxStructuredTextBytes)
            throw new InvalidDataException("Saved HTML and JSON sources must be 10 MiB or smaller.");

        var passages = new PassageCollector(token);
        try
        {
            switch (extension)
            {
                case ".txt":
                case ".md":
                case ".markdown":
                    ReadLines(stream, passages, extension != ".txt");
                    break;
                case ".html":
                case ".htm":
                    await ReadHtmlAsync(stream, passages);
                    break;
                case ".csv":
                    ReadCsv(stream, passages);
                    break;
                case ".json":
                    await ReadJsonAsync(stream, passages);
                    break;
                case ".docx":
                case ".xlsx":
                case ".pptx":
                    ReadOffice(stream, extension, passages);
                    break;
                case ".pdf":
                    await ReadPdfAsync(path, stream, passages);
                    break;
                case ".png":
                case ".jpg":
                case ".jpeg":
                case ".bmp":
                case ".tif":
                case ".tiff":
                    await ReadImagesAsync(path, passages);
                    break;
                default:
                    throw new InvalidDataException("This source format is unsupported.");
            }
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("Save this text source as UTF-8 or Unicode and try again.", error);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The JSON is invalid or exceeds the supported nesting depth.", error);
        }
        catch (XmlException error)
        {
            throw new InvalidDataException("The Office document contains invalid or unsupported XML.", error);
        }
        token.ThrowIfCancellationRequested();
        return passages.Items.Count > 0
            ? passages.Items.AsReadOnly()
            : throw new InvalidDataException("No readable text was found in this source.");
    }

    private static void ReadLines(Stream stream, PassageCollector passages, bool markdown)
    {
        using var reader = new StreamReader(stream, SourceEncoding, detectEncodingFromByteOrderMarks: true);
        var text = new StringBuilder();
        string? section = null;
        char fence = '\0';
        var fenceLength = 0;
        var startLine = 1;
        var endLine = 1;
        for (var lineNumber = 1; reader.ReadLine() is { } line; lineNumber++)
        {
            passages.Token.ThrowIfCancellationRequested();
            var trimmed = line.TrimStart();
            var indentation = line.Length - trimmed.Length;
            if (markdown && indentation <= 3 && trimmed.Length > 0 && trimmed[0] is '`' or '~')
            {
                var markers = trimmed.AsSpan().IndexOfAnyExcept(trimmed[0]);
                if (markers < 0) markers = trimmed.Length;
                if (markers >= 3 && fence == '\0')
                {
                    fence = trimmed[0];
                    fenceLength = markers;
                }
                else if (trimmed[0] == fence && markers >= fenceLength && trimmed.AsSpan(markers).Trim().IsEmpty)
                    fence = '\0';
            }

            var headingLength = markdown && indentation <= 3 && fence == '\0' ? trimmed.AsSpan().IndexOfAnyExcept('#') : -1;
            if (headingLength is >= 1 and <= 6 && char.IsWhiteSpace(trimmed[headingLength]))
            {
                Flush();
                section = trimmed[headingLength..].Trim();
                var withoutClosingMarkers = section.AsSpan().TrimEnd('#');
                if (!withoutClosingMarkers.IsEmpty && withoutClosingMarkers.Length < section.Length && char.IsWhiteSpace(withoutClosingMarkers[^1]))
                    section = withoutClosingMarkers.TrimEnd().ToString();
            }
            else if (markdown && indentation <= 3 && fence == '\0' && text.Length > 0 && endLine == lineNumber - 1
                && trimmed.Length > 0 && trimmed[0] is '=' or '-' && trimmed.AsSpan().TrimEnd().IndexOfAnyExcept(trimmed[0]) < 0)
            {
                section = text.ToString(0, Math.Min(text.Length, 200)).Trim();
                endLine = lineNumber;
                Flush();
                continue;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                Flush();
                continue;
            }
            if (text.Length > 0 && text.Length + line.Length + 1 > MaxPassageCharacters) Flush();
            if (text.Length == 0) startLine = lineNumber;
            else text.Append('\n');
            endLine = lineNumber;
            text.Append(line);
        }
        Flush();

        void Flush()
        {
            if (text.Length == 0) return;
            var lines = startLine == endLine ? $"Line {startLine}" : $"Lines {startLine}–{endLine}";
            passages.Add(section is { Length: > 0 } ? $"{section} · {lines}" : lines, text.ToString());
            text.Clear();
        }
    }

    private static void ReadCsv(Stream stream, PassageCollector passages)
    {
        using var reader = new StreamReader(stream, SourceEncoding, detectEncodingFromByteOrderMarks: true);
        var row = 0;
        foreach (var fields in TableAnalysisSource.ReadCsvRecords(reader, 16_384, 1_000_000, passages.Token))
        {
            if (++row > 100_000)
                throw new InvalidDataException("This CSV exceeds the 100,000-row extraction limit.");
            if (fields.Sum(field => (long)field.Length) > MaxExtractedCharacters)
                throw new InvalidDataException("A CSV row exceeds the extraction limit.");
            if (fields.Any(field => !string.IsNullOrWhiteSpace(field)))
                passages.Add($"Row {row}", string.Join(" | ", fields));
        }
    }

    private static async Task ReadJsonAsync(Stream stream, PassageCollector passages)
    {
        using var reader = new StreamReader(stream, SourceEncoding, detectEncodingFromByteOrderMarks: true);
        using var json = JsonDocument.Parse(await reader.ReadToEndAsync(passages.Token), new JsonDocumentOptions { MaxDepth = 48 });
        ReadValue(json.RootElement, "", null);

        void ReadValue(JsonElement element, string pointer, string? name)
        {
            passages.Token.ThrowIfCancellationRequested();
            if (pointer.Length > 1_500)
                throw new InvalidDataException("This JSON contains an oversized property path.");
            switch (element.ValueKind)
            {
                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var value in element.EnumerateArray()) ReadValue(value, $"{pointer}/{index++}", null);
                    if (index == 0) Add("[]");
                    break;
                case JsonValueKind.Object:
                    var hasProperties = false;
                    foreach (var property in element.EnumerateObject())
                    {
                        hasProperties = true;
                        var key = property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                        ReadValue(property.Value, $"{pointer}/{key}", property.Name);
                    }
                    if (!hasProperties) Add("{}");
                    break;
                default:
                    Add(element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.GetRawText());
                    break;
            }

            void Add(string value) => passages.Add(pointer.Length == 0 ? "JSON root" : $"JSON {pointer}",
                name is null ? value : $"{name}: {value}");
        }
    }

    private sealed class PassageCollector(CancellationToken token)
    {
        private int _characters;
        public CancellationToken Token { get; } = token;
        public List<ExtractedPassage> Items { get; } = [];

        public void Add(string locator, string text)
        {
            Token.ThrowIfCancellationRequested();
            var remaining = text.AsSpan().Trim();
            if (remaining.IsEmpty) return;
            if (remaining.Length > MaxExtractedCharacters - _characters)
                throw new InvalidDataException("This source exceeds the 5 million character extraction limit.");
            _characters += remaining.Length;
            locator = locator.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (locator.Length > 1_600) locator = locator[..1_599] + "…";

            var needsParts = remaining.Length > MaxPassageCharacters;
            for (var part = 1; !remaining.IsEmpty; part++)
            {
                if (Items.Count >= MaxPassages)
                    throw new InvalidDataException("This source contains too many passages. Import it in smaller sections.");
                var length = Math.Min(MaxPassageCharacters, remaining.Length);
                if (length < remaining.Length)
                {
                    var boundary = remaining[..length].LastIndexOfAny(' ', '\t', '\n');
                    if (boundary >= MaxPassageCharacters / 2) length = boundary;
                    if (char.IsHighSurrogate(remaining[length - 1])) length--;
                }
                Items.Add(new ExtractedPassage(needsParts ? $"{locator} · Part {part}" : locator,
                    remaining[..length].TrimEnd().ToString()));
                remaining = remaining[length..].TrimStart();
            }
        }
    }
}
