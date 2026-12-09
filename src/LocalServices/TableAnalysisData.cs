using System.Globalization;

namespace Arcanum.LocalServices;

public enum TableCellKind { Unspecified, Text, Number, Date, Boolean, Error }
public enum TableFilterOperator { Contains, Equals, AtLeast, AtMost, IsBlank, IsNotBlank }

public sealed record TableCell(string Text, bool IsFormula = false, TableCellKind Kind = TableCellKind.Unspecified)
{
    internal static readonly TableCell Blank = new("");
    public bool IsBlank => string.IsNullOrWhiteSpace(Text);
    public string DisplayText => IsFormula ? (IsBlank ? "[No cached value]" : Text + " [cached]") : Text;

    internal bool TryNumber(out decimal number)
    {
        number = 0;
        return (Kind is TableCellKind.Unspecified or TableCellKind.Number)
            && decimal.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }
}

public sealed record TableColumn(string Name, string SourceLabel)
{
    public string DisplayName => $"{SourceLabel} · {Name}";
}

public sealed record TableRow(int SourceRow, IReadOnlyList<TableCell> Cells);
public sealed record TableColumnProfile(
    string Column, string Type, int FilledCount, int BlankCount, int DistinctCount, int FormulaCount,
    decimal? Minimum, decimal? Maximum);
public sealed record TableFilter(int ColumnIndex, TableFilterOperator Operator, string Value);
public sealed record TableGroup(string Label, int RowCount, int NumericCount, decimal Sum);
public sealed record TableChartBar(string Label, decimal Value);
public sealed record TableAnalysisResult(
    IReadOnlyList<TableRow> Rows, IReadOnlyList<TableGroup> Groups, TableGroup Totals, bool HasMeasure,
    IReadOnlyList<TableChartBar> Chart, string ChartTitle, int ChartGroupCount);

public sealed class TableAnalysisData(string provenance, string selectedRange, IReadOnlyList<TableColumn> columns,
    IReadOnlyList<TableRow> rows, bool headerHasFormula = false)
{
    public string Provenance { get; } = provenance;
    public string SelectedRange { get; } = selectedRange;
    public IReadOnlyList<TableColumn> Columns { get; } = columns;
    public IReadOnlyList<TableRow> Rows { get; } = rows;
    public bool HeaderHasFormula { get; } = headerHasFormula;

    public IReadOnlyList<TableColumnProfile> Profile()
    {
        var profiles = new TableColumnProfile[Columns.Count];
        for (var index = 0; index < Columns.Count; index++)
        {
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            var kinds = new HashSet<TableCellKind>();
            var filled = 0;
            var formulas = 0;
            decimal? minimum = null;
            decimal? maximum = null;
            foreach (var row in Rows)
            {
                var cell = row.Cells[index];
                if (cell.IsFormula)
                    formulas++;
                if (cell.IsBlank)
                    continue;
                filled++;
                distinct.Add(cell.Text);
                if (cell.TryNumber(out var number))
                {
                    minimum = minimum.HasValue ? Math.Min(minimum.Value, number) : number;
                    maximum = maximum.HasValue ? Math.Max(maximum.Value, number) : number;
                    kinds.Add(TableCellKind.Number);
                }
                else
                    kinds.Add(cell.Kind == TableCellKind.Unspecified ? TableCellKind.Text : cell.Kind);
            }
            var type = kinds.Count switch
            {
                0 => "Blank",
                1 => kinds.Single().ToString(),
                _ => "Mixed"
            };
            profiles[index] = new(Columns[index].DisplayName, type, filled, Rows.Count - filled, distinct.Count,
                formulas, minimum, maximum);
        }
        return profiles;
    }

    public TableAnalysisResult Analyze(TableFilter? filter, int? groupColumn, int? valueColumn)
    {
        var matched = new List<TableRow>();
        var groups = new Dictionary<string, GroupCounter>(StringComparer.Ordinal);
        var totals = new GroupCounter();
        decimal filterNumber = 0;
        if ((filter?.Operator is TableFilterOperator.AtLeast or TableFilterOperator.AtMost)
            && !decimal.TryParse(filter.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out filterNumber))
            throw new ArgumentException("Enter a numeric filter value using a decimal point.");

        foreach (var row in Rows)
        {
            if (filter is not null && !Matches(row.Cells[filter.ColumnIndex], filter, filterNumber))
                continue;
            matched.Add(row);
            var number = 0m;
            var hasNumber = valueColumn is int measure && row.Cells[measure].TryNumber(out number);
            totals.Add(hasNumber, number);
            if (groupColumn is int key)
            {
                var cell = row.Cells[key];
                var label = cell.IsBlank ? "" : cell.Text;
                if (!groups.TryGetValue(label, out var group))
                    groups.Add(label, group = new GroupCounter());
                group.Add(hasNumber, number);
            }
        }

        var measureName = valueColumn is int valueIndex ? $"Sum of {Columns[valueIndex].Name}" : "Row count";
        var chartTitle = groupColumn is int groupIndex ? $"{measureName} by {Columns[groupIndex].Name}" : measureName;
        var overall = totals.Snapshot("All matching rows");
        var summaries = groups.OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Value.Snapshot(group.Key)).ToArray();
        var chart = (groupColumn.HasValue ? summaries : [overall])
            .Where(group => !valueColumn.HasValue || group.NumericCount > 0)
            .Where(group => group.RowCount > 0)
            .Select(group => new TableChartBar(GroupLabel(group.Label), valueColumn.HasValue ? group.Sum : group.RowCount))
            .OrderByDescending(bar => decimal.Abs(bar.Value))
            .ToArray();
        return new(matched, summaries, overall, valueColumn.HasValue, chart.Take(12).ToArray(), chartTitle, chart.Length);
    }

    public void WriteRows(TextWriter writer, TableAnalysisResult result)
    {
        WriteCsvLine(writer, new[] { "Source row" }.Concat(Columns.Select(column => column.Name)));
        foreach (var row in result.Rows)
            WriteCsvLine(writer, new[] { row.SourceRow.ToString(CultureInfo.InvariantCulture) }
                .Concat(row.Cells.Select(cell => cell.Text)));
    }

    public static void WriteSummary(TextWriter writer, TableAnalysisResult result)
    {
        WriteCsvLine(writer, ["Kind", "Group", "Rows", "Numeric values", "Total"]);
        foreach (var group in result.Groups)
            WriteGroup(writer, "Group", group, result.HasMeasure);
        WriteGroup(writer, "Total", result.Totals, result.HasMeasure);
    }

    public static string GroupLabel(string label) => label.Length == 0 ? "(blank cell)" : label;

    private static void WriteGroup(TextWriter writer, string kind, TableGroup group, bool hasMeasure)
    {
        WriteCsvLine(writer,
        [
            kind, group.Label, group.RowCount.ToString(CultureInfo.InvariantCulture),
            hasMeasure ? group.NumericCount.ToString(CultureInfo.InvariantCulture) : "",
            hasMeasure && group.NumericCount > 0 ? group.Sum.ToString(CultureInfo.InvariantCulture) : ""
        ]);
    }

    private static bool Matches(TableCell cell, TableFilter filter, decimal filterNumber) => filter.Operator switch
    {
        TableFilterOperator.Contains => cell.Text.Contains(filter.Value, StringComparison.OrdinalIgnoreCase),
        TableFilterOperator.Equals => cell.Text.Equals(filter.Value, StringComparison.OrdinalIgnoreCase),
        TableFilterOperator.AtLeast => cell.TryNumber(out var number) && number >= filterNumber,
        TableFilterOperator.AtMost => cell.TryNumber(out var number) && number <= filterNumber,
        TableFilterOperator.IsBlank => cell.IsBlank,
        TableFilterOperator.IsNotBlank => !cell.IsBlank,
        _ => false
    };

    private static void WriteCsvLine(TextWriter writer, IEnumerable<string> values)
    {
        writer.Write(string.Join(",", values.Select(value =>
        {
            var leading = value.AsSpan().TrimStart();
            if (!leading.IsEmpty && leading[0] is '=' or '+' or '-' or '@'
                && !decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                value = "'" + value;
            return value.IndexOfAny([',', '"', '\r', '\n']) < 0
                ? value
                : "\"" + value.Replace("\"", "\"\"") + "\"";
        })));
        writer.Write("\r\n");
    }

    private sealed class GroupCounter
    {
        private int rows;
        private int numeric;
        private decimal sum;

        public void Add(bool hasNumber, decimal number)
        {
            rows++;
            if (hasNumber)
            {
                numeric++;
                sum += number;
            }
        }

        public TableGroup Snapshot(string label) => new(label, rows, numeric, sum);
    }
}
