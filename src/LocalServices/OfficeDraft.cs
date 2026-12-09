using System.Globalization;
using System.Text.Json;

namespace Arcanum.LocalServices;

public enum OfficeDraftKind { Presentation, Workbook }

public sealed record OfficeSlide(string Title, IReadOnlyList<string> Bullets, string Notes);
public sealed record OfficeCell(string Value, TableCellKind Kind);

public sealed record OfficeDraft(OfficeDraftKind Kind, string Title, IReadOnlyList<OfficeSlide> Slides,
    IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<OfficeCell>> Rows)
{
    private const int MaxColumns = 16;
    private const int MaxRows = 2000;
    public const string PresentationExample = """{"slides":[{"title":"Slide heading","bullets":["Main point"],"notes":"Presenter notes"}]}""";
    public const string WorkbookExample = """{"columns":["Name","Amount"],"rows":[["Example",42]]}""";

    public static JsonElement ResponseSchema(OfficeDraftKind kind)
    {
        var schema = kind == OfficeDraftKind.Presentation ? """
            {"type":"object","required":["slides"],"properties":{"slides":{"type":"array","minItems":1,"maxItems":8,
              "items":{"type":"object","required":["title","bullets","notes"],"properties":{
                "title":{"type":"string"},"bullets":{"type":"array","minItems":1,"maxItems":5,"items":{"type":"string"}},
                "notes":{"type":"string"}},"additionalProperties":false}}},"additionalProperties":false}
            """ : """
            {"type":"object","required":["columns","rows"],"properties":{
              "columns":{"type":"array","minItems":1,"maxItems":16,"items":{"type":"string"}},
              "rows":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"array","minItems":1,"maxItems":16,
                "items":{"anyOf":[{"type":"string"},{"type":"number"},{"type":"boolean"},{"type":"null"}]}}}},
              "additionalProperties":false}
            """;
        using var document = JsonDocument.Parse(schema);
        return document.RootElement.Clone();
    }

    public static OfficeDraft Parse(OfficeDraftKind kind, string title, string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 12 });
            var root = document.RootElement;
            if (kind == OfficeDraftKind.Presentation)
            {
                var slides = root.GetProperty("slides").EnumerateArray().Select(slide => new OfficeSlide(
                    RequiredText(slide.GetProperty("title").GetString(), 90, "slide title"),
                    slide.GetProperty("bullets").EnumerateArray()
                        .Select(point => RequiredText(point.GetString(), 155, "bullet")).ToArray(),
                    OptionalText(slide.GetProperty("notes").GetString(), 1200, "speaker notes"))).ToArray();
                if (slides.Length is < 1 or > 8 || slides.Any(slide => slide.Bullets.Count is < 1 or > 5))
                    throw new InvalidDataException("Use one to eight slides with one to five bullets on each.");
                return new(kind, RequiredText(title, 120, "file title"), slides, [], []);
            }

            var columns = root.GetProperty("columns").EnumerateArray()
                .Select(column => RequiredText(column.GetString(), 120, "column header")).ToArray();
            var rows = root.GetProperty("rows").EnumerateArray()
                .Select(row => (IReadOnlyList<OfficeCell>)row.EnumerateArray().Select(ReadCell).ToArray()).ToArray();
            return Workbook(title, columns, rows);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("The model returned an incomplete Office draft. Try a shorter, more specific brief.", error);
        }
    }

    public static OfficeDraft FromCsv(string path, CancellationToken token)
    {
        var data = TableAnalysisSource.Open(path).Read("CSV", cancellationToken: token);
        if (data.Columns.Count > MaxColumns || data.Rows.Count > MaxRows)
            throw new InvalidDataException($"Choose a CSV with up to {MaxColumns} columns and {MaxRows} rows.");
        var rows = data.Rows.Select(row => (IReadOnlyList<OfficeCell>)row.Cells.Select(cell =>
        {
            var value = OptionalText(cell.Text, 32767, "cell", trim: false);
            // Keep identifier-like strings, such as ZIP codes, as text.
            var numeric = cell.TryNumber(out var number) && !HasLeadingZero(value);
            return numeric ? new OfficeCell(number.ToString(CultureInfo.InvariantCulture), TableCellKind.Number)
                : new OfficeCell(value, TableCellKind.Text);
        }).ToArray()).ToArray();
        return Workbook(Path.GetFileNameWithoutExtension(path), data.Columns.Select(column => column.Name).ToArray(), rows);
    }

    public bool CanChart => NumericColumns.Count is > 0 && NumericColumns.Count < Columns.Count &&
        Rows.Count is >= 2 and <= 40;

    private static bool HasLeadingZero(string value)
    {
        var digits = value.AsSpan().TrimStart();
        if (digits.Length > 0 && digits[0] is '-' or '+')
            digits = digits[1..];
        return digits.Length > 1 && digits[0] == '0' && char.IsAsciiDigit(digits[1]);
    }

    public IReadOnlyList<int> NumericColumns => Enumerable.Range(0, Columns.Count)
        .Where(column => Rows.Any(row => row[column].Kind == TableCellKind.Number) &&
            Rows.All(row => row[column].Kind == TableCellKind.Number || row[column].Value.Length == 0)).ToArray();

    private static OfficeDraft Workbook(string title, string[] columns, IReadOnlyList<OfficeCell>[] rows)
    {
        if (columns.Length is < 1 or > MaxColumns || rows.Length is < 1 or > MaxRows ||
            rows.Any(row => row.Count != columns.Length))
            throw new InvalidDataException($"Use 1–{MaxColumns} columns and 1–{MaxRows} complete rows. Every row needs the same number of cells.");
        return new(OfficeDraftKind.Workbook, RequiredText(title, 120, "file title"), [], columns, rows);
    }

    private static OfficeCell ReadCell(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var number) =>
            new(number.ToString(CultureInfo.InvariantCulture), TableCellKind.Number),
        JsonValueKind.String => new(OptionalText(value.GetString(), 32767, "cell", trim: false), TableCellKind.Text),
        JsonValueKind.True => new("1", TableCellKind.Boolean),
        JsonValueKind.False => new("0", TableCellKind.Boolean),
        JsonValueKind.Null => new("", TableCellKind.Text),
        _ => throw new InvalidDataException("Workbook cells must contain plain text, a number, a yes/no value, or a blank.")
    };

    private static string RequiredText(string? value, int maximum, string field)
    {
        var text = OptionalText(value, maximum, field);
        return text.Length > 0 ? text : throw new InvalidDataException($"The {field} is blank.");
    }

    private static string OptionalText(string? value, int maximum, string field, bool trim = true)
    {
        var text = trim ? value?.Trim() ?? "" : value ?? "";
        if (text.Length > maximum)
            throw new InvalidDataException($"The {field} exceeds {maximum:N0} characters. Try a shorter brief.");
        return text;
    }
}

