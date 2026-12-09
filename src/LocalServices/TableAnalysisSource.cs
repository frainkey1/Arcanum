using System.Globalization;
using System.Text;

namespace Arcanum.LocalServices;

public sealed partial class TableAnalysisSource
{
    private const long FileLimit = 64 * 1024 * 1024;
    private const int RowLimit = 50_000;
    private const int ColumnLimit = 256;
    private const int CellLimit = 500_000;
    private const int CellTextLimit = 1_000_000;
    private readonly string path;
    private readonly string displayName;
    private readonly Dictionary<string, string>? worksheetParts;

    private TableAnalysisSource(string path, string displayName, Dictionary<string, string>? worksheetParts)
    {
        this.path = path;
        this.displayName = displayName;
        this.worksheetParts = worksheetParts;
        Sheets = worksheetParts?.Keys.ToArray() ?? ["CSV"];
    }

    public bool IsWorkbook => worksheetParts is not null;
    public IReadOnlyList<string> Sheets { get; }

    public static TableAnalysisSource Open(string path, string? displayName = null)
    {
        displayName ??= Path.GetFileName(path);
        if (new FileInfo(path).Length > FileLimit)
            throw new InvalidDataException("This snapshot exceeds the 64 MB table analysis limit.");
        return Path.GetExtension(displayName).ToLowerInvariant() switch
        {
            ".csv" => new TableAnalysisSource(path, displayName, null),
            ".xlsx" => new TableAnalysisSource(path, displayName, ReadWorksheetParts(path)),
            _ => throw new NotSupportedException("Table analysis accepts CSV and XLSX snapshots.")
        };
    }

    public TableAnalysisData Read(string sheet, string? range = null, bool firstRowIsHeader = true,
        CancellationToken cancellationToken = default)
    {
        if (!IsWorkbook)
            return ReadCsv(firstRowIsHeader, cancellationToken);
        if (!worksheetParts!.TryGetValue(sheet, out var part))
            throw new ArgumentException("Choose a worksheet from this workbook.", nameof(sheet));
        return ReadWorkbookSheet(sheet, part, range, firstRowIsHeader, cancellationToken);
    }

    private TableAnalysisData ReadCsv(bool firstRowIsHeader, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        var records = new List<string[]>();
        var filledCells = 0;
        foreach (var record in ReadCsvRecords(reader, ColumnLimit, CellTextLimit, cancellationToken))
        {
            if (records.Count >= RowLimit)
                throw new InvalidDataException("The CSV exceeds the 50,000-row analysis limit.");
            filledCells += record.Length;
            if (filledCells > CellLimit)
                throw new InvalidDataException("The CSV exceeds the 500,000-cell table analysis limit.");
            records.Add(record);
        }
        var width = records.Count == 0 ? 0 : records.Max(record => record.Length);
        if ((long)records.Count * width > CellLimit)
            throw new InvalidDataException("This CSV exceeds the 500,000-cell table analysis limit.");
        var columns = Enumerable.Range(0, width)
            .Select(index => MakeColumn((index + 1).ToString(CultureInfo.InvariantCulture),
                firstRowIsHeader && index < records[0].Length ? CsvCell(records[0][index]) : null))
            .ToArray();
        var rows = new List<TableRow>(records.Count);
        for (var row = firstRowIsHeader ? 1 : 0; row < records.Count; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = records[row];
            var cells = new TableCell[width];
            for (var column = 0; column < width; column++)
                cells[column] = column < record.Length ? CsvCell(record[column]) : TableCell.Blank;
            rows.Add(new TableRow(row + 1, cells));
        }
        var selected = records.Count == 0 ? "empty CSV" : $"rows 1–{records.Count} · columns 1–{width}";
        return new TableAnalysisData($"{displayName} · {selected}", selected, columns, rows);
    }

    internal static IEnumerable<string[]> ReadCsvRecords(TextReader reader, int maximumColumns, int maximumCellCharacters,
        CancellationToken cancellationToken, char delimiter = ',')
    {
        var record = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var atClosingQuote = false;
        var hasRecord = false;
        var recordNumber = 1;
        int next;
        while ((next = reader.Read()) != -1)
        {
            hasRecord = true;
            var character = (char)next;
            if (inQuotes)
            {
                if (character != '"')
                    field.Append(character);
                else if (reader.Peek() == '"')
                {
                    reader.Read();
                    field.Append('"');
                }
                else
                {
                    inQuotes = false;
                    atClosingQuote = true;
                }
            }
            else if (character == delimiter || character is '\r' or '\n')
            {
                FinishField();
                if (character != delimiter)
                {
                    if (character == '\r' && reader.Peek() == '\n')
                        reader.Read();
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return record.ToArray();
                    record.Clear();
                    recordNumber++;
                    hasRecord = false;
                }
            }
            else if (character == '"' && field.Length == 0 && !atClosingQuote)
                inQuotes = true;
            else if (character == '"' || atClosingQuote)
                throw new InvalidDataException($"Invalid CSV quoting in row {recordNumber}.");
            else
                field.Append(character);
            if (field.Length > maximumCellCharacters)
                throw new InvalidDataException($"A CSV field in row {recordNumber} exceeds the {maximumCellCharacters:N0}-character limit.");
        }
        if (inQuotes)
            throw new InvalidDataException($"Unclosed CSV quote in row {recordNumber}.");
        if (hasRecord)
        {
            FinishField();
            cancellationToken.ThrowIfCancellationRequested();
            yield return record.ToArray();
        }

        void FinishField()
        {
            if (record.Count >= maximumColumns)
                throw new InvalidDataException($"CSV row {recordNumber} exceeds the {maximumColumns:N0}-column limit.");
            record.Add(field.ToString());
            field.Clear();
            atClosingQuote = false;
        }
    }

    private static TableCell CsvCell(string text) => text.Length == 0 ? TableCell.Blank : new TableCell(text);

    private static TableColumn MakeColumn(string label, TableCell? header) =>
        new(header is null || header.IsBlank ? $"Column {label}" : header.Text, label);
}
