using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Arcanum.LocalServices;

public sealed partial class TableAnalysisSource
{
    private const long WorkbookPartLimit = 24 * 1024 * 1024;
    private const int ExcelRows = 1_048_576;
    private const int ExcelColumns = 16_384;
    private static readonly Regex CellAddress = new(@"^\$?([A-Za-z]{1,3})\$?([1-9][0-9]{0,6})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex StyleLiterals = new(@"""[^""]*""|\\.|\[[^\]]+\]|_.|\*.",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static Dictionary<string, string> ReadWorksheetParts(string path)
    {
        using var package = OpenWorkbook(path);
        var workbook = LoadPart(package, "xl/workbook.xml")!;
        var relations = LoadPart(package, "xl/_rels/workbook.xml.rels")!;
        var targets = relations.Elements()
            .Where(relation => Attribute(relation, "Type").EndsWith("/worksheet", StringComparison.Ordinal))
            .Where(relation => !Attribute(relation, "TargetMode").Equals("External", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(relation => Attribute(relation, "Id"), relation => WorkbookPart(Attribute(relation, "Target")),
                StringComparer.Ordinal);
        var worksheets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sheet in workbook.Descendants().Where(element => element.Name.LocalName == "sheet"))
        {
            var name = Attribute(sheet, "name");
            if (name.Length > 0 && targets.TryGetValue(Attribute(sheet, "id"), out var part))
                worksheets.Add(name, part);
        }
        if (worksheets.Count == 0)
            throw new InvalidDataException("This workbook has no readable local worksheets.");
        return worksheets;
    }

    private TableAnalysisData ReadWorkbookSheet(string sheet, string part, string? range, bool firstRowIsHeader,
        CancellationToken cancellationToken)
    {
        var area = string.IsNullOrWhiteSpace(range) ? null : WorksheetArea.Parse(range);
        area?.ValidateSize();
        using var package = OpenWorkbook(path);
        var worksheet = LoadPart(package, part)!;
        cancellationToken.ThrowIfCancellationRequested();
        var sharedStrings = LoadPart(package, "xl/sharedStrings.xml", optional: true)?
            .Elements().Where(element => element.Name.LocalName == "si").Select(ReadRichText).ToArray() ?? [];
        var dateStyles = ReadDateStyles(LoadPart(package, "xl/styles.xml", optional: true));
        var workbookProperties = LoadPart(package, "xl/workbook.xml")!.Elements()
            .FirstOrDefault(element => element.Name.LocalName == "workbookPr");
        var use1904Dates = workbookProperties is not null && Attribute(workbookProperties, "date1904") is "1" or "true";
        var values = ReadWorkbookCells(worksheet, area, sharedStrings, dateStyles, use1904Dates, cancellationToken);
        if (area is null && values.Count == 0)
            return new TableAnalysisData($"{displayName} · {sheet} (empty worksheet)", "", [], []);
        area ??= new WorksheetArea(values.Keys.Min(cell => cell.Row), values.Keys.Min(cell => cell.Column),
            values.Keys.Max(cell => cell.Row), values.Keys.Max(cell => cell.Column));
        area.ValidateSize();

        var columns = new List<TableColumn>(area.Width);
        var headerHasFormula = false;
        for (var column = area.FirstColumn; column <= area.LastColumn; column++)
        {
            var header = firstRowIsHeader ? values.GetValueOrDefault((area.FirstRow, column)) : null;
            headerHasFormula |= header?.IsFormula == true;
            columns.Add(MakeColumn(ColumnLetters(column), header));
        }
        var rows = new List<TableRow>(area.Height);
        for (var row = area.FirstRow + (firstRowIsHeader ? 1 : 0); row <= area.LastRow; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cells = new TableCell[area.Width];
            for (var column = area.FirstColumn; column <= area.LastColumn; column++)
                cells[column - area.FirstColumn] = values.GetValueOrDefault((row, column), TableCell.Blank);
            rows.Add(new TableRow(row, cells));
        }
        var selected = area.ToString();
        return new TableAnalysisData($"{displayName} · {sheet}!{selected}", selected, columns, rows, headerHasFormula);
    }

    private static Dictionary<(int Row, int Column), TableCell> ReadWorkbookCells(XElement worksheet,
        WorksheetArea? area, IReadOnlyList<string> sharedStrings, IReadOnlyDictionary<int, DateStyle> dateStyles,
        bool use1904Dates, CancellationToken cancellationToken)
    {
        var values = new Dictionary<(int Row, int Column), TableCell>();
        var excelRow = 0;
        var sheetData = worksheet.Elements().FirstOrDefault(element => element.Name.LocalName == "sheetData");
        if (sheetData is null)
            return values;
        foreach (var row in sheetData.Elements().Where(element => element.Name.LocalName == "row"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rowReference = Attribute(row, "r");
            excelRow = rowReference.Length == 0 ? excelRow + 1 : ParseSheetRow(rowReference);
            var excelColumn = 0;
            foreach (var cell in row.Elements().Where(element => element.Name.LocalName == "c"))
            {
                var reference = Attribute(cell, "r");
                var coordinates = reference.Length == 0 ? (excelRow, excelColumn + 1) : ParseAddress(reference);
                excelColumn = coordinates.Item2;
                if (area is not null && !area.Contains(coordinates))
                    continue;
                var value = ReadWorkbookCell(cell, sharedStrings, dateStyles, use1904Dates);
                if (value.Text.Length == 0 && !value.IsFormula)
                    continue;
                if (coordinates.Item1 > ExcelRows || excelColumn > ExcelColumns || !values.TryAdd(coordinates, value))
                    throw new InvalidDataException("The worksheet contains an invalid or duplicate cell address.");
                if (values.Count > CellLimit)
                    throw new InvalidDataException("This worksheet exceeds the 500,000-cell analysis limit. Enter a narrower range.");
            }
        }
        return values;
    }

    private static TableCell ReadWorkbookCell(XElement cell, IReadOnlyList<string> sharedStrings,
        IReadOnlyDictionary<int, DateStyle> dateStyles, bool use1904Dates)
    {
        var type = Attribute(cell, "t");
        var stored = Child(cell, "v")?.Value ?? "";
        var formula = Child(cell, "f") is not null;
        if (stored.Length == 0 && formula)
            return new TableCell("", true);
        if (type == "s")
        {
            if (!int.TryParse(stored, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index >= sharedStrings.Count)
                throw new InvalidDataException("The worksheet contains an invalid shared string reference.");
            return MakeCell(sharedStrings[index], TableCellKind.Text);
        }
        if (type == "inlineStr")
            return MakeCell(Child(cell, "is") is { } inline ? ReadRichText(inline) : "", TableCellKind.Text);
        if (type == "str")
            return MakeCell(stored, TableCellKind.Text);
        if (type == "e")
            return MakeCell(stored, TableCellKind.Error);
        if (type == "b")
            return MakeCell(stored switch { "1" => "TRUE", "0" => "FALSE", _ => stored }, TableCellKind.Boolean);
        if (type == "d")
            return MakeCell(stored, TableCellKind.Date);
        if (int.TryParse(Attribute(cell, "s"), out var style) && dateStyles.TryGetValue(style, out var dateStyle)
            && double.TryParse(stored, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
            && TryDisplayDate(serial, dateStyle, use1904Dates, out var date))
            return MakeCell(date, TableCellKind.Date);
        return MakeCell(stored, TableCellKind.Number);

        TableCell MakeCell(string text, TableCellKind kind) => text.Length > CellTextLimit
            ? throw new InvalidDataException("A workbook cell exceeds the one-million-character analysis limit.")
            : new TableCell(text, formula, kind);
    }

    private static IReadOnlyDictionary<int, DateStyle> ReadDateStyles(XElement? styles)
    {
        var customFormats = styles?.Elements().FirstOrDefault(element => element.Name.LocalName == "numFmts")?
            .Elements().ToDictionary(element => Attribute(element, "numFmtId"),
                element => Attribute(element, "formatCode"), StringComparer.Ordinal) ?? [];
        var formats = styles?.Elements().FirstOrDefault(element => element.Name.LocalName == "cellXfs")?.Elements() ?? [];
        var result = new Dictionary<int, DateStyle>();
        var index = 0;
        foreach (var format in formats)
        {
            var id = Attribute(format, "numFmtId");
            if (int.TryParse(id, out var number))
            {
                if (number is >= 14 and <= 17)
                    result.Add(index, DateStyle.Date);
                else if (number is >= 18 and <= 21 or 45 or 47)
                    result.Add(index, DateStyle.Time);
                else if (number == 22)
                    result.Add(index, DateStyle.DateAndTime);
                else if (customFormats.TryGetValue(id, out var code))
                {
                    var tokens = StyleLiterals.Replace(code.ToLowerInvariant(), "");
                    var hasDate = tokens.Contains('y') || tokens.Contains('d');
                    var hasTime = tokens.Contains('h') || tokens.Contains('s');
                    if (hasDate || hasTime)
                        result.Add(index, hasDate ? (hasTime ? DateStyle.DateAndTime : DateStyle.Date) : DateStyle.Time);
                }
            }
            index++;
        }
        return result;
    }

    private static bool TryDisplayDate(double serial, DateStyle style, bool use1904Dates, out string result)
    {
        result = "";
        if (!double.IsFinite(serial) || serial < 0 || serial >= 2_957_000)
            return false;
        var epoch = use1904Dates ? new DateTime(1904, 1, 1)
            : serial < 60 ? new DateTime(1899, 12, 31) : new DateTime(1899, 12, 30);
        try
        {
            var value = epoch.AddDays(serial);
            if (style == DateStyle.Time)
                result = value.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            else
            {
                var date = !use1904Dates && Math.Floor(serial) == 60
                    ? "1900-02-29" : value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                result = style == DateStyle.Date ? date : date + value.ToString(" HH:mm:ss", CultureInfo.InvariantCulture);
            }
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static ZipArchive OpenWorkbook(string path)
    {
        var archive = ZipFile.OpenRead(path);
        try
        {
            if (archive.Entries.Count > 10_000)
                throw new InvalidDataException("The workbook contains too many package entries for table analysis.");
            return archive;
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static XElement? LoadPart(ZipArchive package, string part, bool optional = false)
    {
        var entry = package.GetEntry(part);
        if (optional && entry is null)
            return null;
        if (entry is null)
            throw new InvalidDataException($"A required workbook part is missing ({part}).");
        if (entry.Length > WorkbookPartLimit)
            throw new InvalidDataException("A workbook part exceeds the 24 MB table analysis limit.");
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = WorkbookPartLimit
        });
        return XElement.Load(reader);
    }

    private static string WorkbookPart(string target)
    {
        if (target.Length == 0 || target.Contains(':') || target.Contains('\\') || target.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("The workbook contains an invalid worksheet target.");
        var parts = new List<string>();
        if (!target.StartsWith('/'))
            parts.Add("xl");
        foreach (var segment in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (parts.Count == 0)
                    throw new InvalidDataException("The workbook contains an invalid worksheet target.");
                parts.RemoveAt(parts.Count - 1);
            }
            else if (segment != ".")
                parts.Add(segment);
        }
        return string.Join('/', parts);
    }

    private static XElement? Child(XElement element, string name) =>
        element.Elements().FirstOrDefault(child => child.Name.LocalName == name);
    private static string Attribute(XElement element, string name) =>
        element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == name)?.Value ?? "";

    private static string ReadRichText(XElement value) =>
        string.Concat(value.Elements().SelectMany(element => element.Name.LocalName switch
        {
            "t" => new[] { element.Value },
            "r" => element.Elements().Where(text => text.Name.LocalName == "t").Select(text => text.Value),
            _ => []
        }));

    private static int ParseSheetRow(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var row)
            || row is < 1 or > ExcelRows)
            throw new InvalidDataException("The worksheet contains an invalid row number.");
        return row;
    }

    private static (int Row, int Column) ParseAddress(string text)
    {
        var match = CellAddress.Match(text);
        if (!match.Success)
            throw new InvalidDataException("Enter Excel cell addresses such as B3 or B3:D20.");
        var column = 0;
        foreach (var letter in match.Groups[1].Value)
            column = column * 26 + char.ToUpperInvariant(letter) - 'A' + 1;
        if (column > ExcelColumns)
            throw new InvalidDataException("Excel columns must be between A and XFD.");
        return (ParseSheetRow(match.Groups[2].Value), column);
    }

    private static string ColumnLetters(int column)
    {
        var result = "";
        while (column > 0)
        {
            column--;
            result = (char)('A' + column % 26) + result;
            column /= 26;
        }
        return result;
    }

    private enum DateStyle { Date, Time, DateAndTime }

    private sealed record WorksheetArea(int FirstRow, int FirstColumn, int LastRow, int LastColumn)
    {
        public int Width => LastColumn - FirstColumn + 1;
        public int Height => LastRow - FirstRow + 1;
        public bool Contains((int Row, int Column) cell) =>
            cell.Row >= FirstRow && cell.Row <= LastRow && cell.Column >= FirstColumn && cell.Column <= LastColumn;

        public static WorksheetArea Parse(string range)
        {
            var parts = range.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length is < 1 or > 2)
                throw new InvalidDataException("Enter one Excel cell or a range such as B3:D20.");
            var first = ParseAddress(parts[0]);
            var last = parts.Length == 1 ? first : ParseAddress(parts[1]);
            if (first.Row > last.Row || first.Column > last.Column)
                throw new InvalidDataException("Enter the top-left cell followed by the bottom-right cell.");
            return new WorksheetArea(first.Row, first.Column, last.Row, last.Column);
        }

        public void ValidateSize()
        {
            if (Width > ColumnLimit || Height > RowLimit || (long)Width * Height > CellLimit)
                throw new InvalidDataException("Choose a range within 50,000 rows, 256 columns and 500,000 cells.");
        }

        public override string ToString() => $"{ColumnLetters(FirstColumn)}{FirstRow}:{ColumnLetters(LastColumn)}{LastRow}";
    }
}
