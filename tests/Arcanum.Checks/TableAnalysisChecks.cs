using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media.Imaging;
using Arcanum.Desktop;
using Arcanum.LocalServices;
using Microsoft.VisualBasic.FileIO;

internal static class TableAnalysisChecks
{
    internal static void Run(string directory)
    {
        var scratch = Path.Combine(directory, "table-analysis");
        Directory.CreateDirectory(scratch);
        CheckCsv(scratch);
        CheckWorkbook(scratch);
        Console.WriteLine("Table analysis passed for CSV provenance, workbook ranges, cached formulas, profiles, filters, totals, CSV exports and PNG decoding.");
    }

    private static void CheckCsv(string scratch)
    {
        var snapshot = Path.Combine(scratch, "table-snapshot.csv");
        File.WriteAllText(snapshot, "Team,Amount,Note\r\nBlue,4,\"a, b\"\r\nBlue,7,\"multi\r\nline\"\r\nRed,-3,=1+1\r\nRed,,none\r\n", Encoding.UTF8);
        var source = TableAnalysisSource.Open(snapshot, "Quarter.csv");
        var table = source.Read("CSV");
        Equal("Quarter.csv · rows 1–5 · columns 1–3", table.Provenance, "CSV identifies records, not physical lines");
        Equal(4, table.Rows[2].SourceRow, "A quoted newline stays within its logical record");
        var profile = table.Profile()[1];
        Equal("Number", profile.Type, "Numbers and blanks profile as numeric");
        Equal(1, profile.BlankCount, "Blank amounts are counted");
        Equal(-3m, profile.Minimum, "Minimum retains negative values");
        var result = table.Analyze(new TableFilter(1, TableFilterOperator.AtLeast, "4"), 0, 1);
        Equal(2, result.Totals.RowCount, "Numeric filter controls the summary");
        Equal(11m, result.Groups.Single().Sum, "Same group accumulates the matching values");
        Equal(3, result.Rows[^1].SourceRow, "Filtered rows keep original provenance");
        var all = table.Analyze(null, 0, 1);
        Equal(8m, all.Totals.Sum, "Totals span all matched groups");
        Equal(3, all.Totals.NumericCount, "The numeric count excludes blanks");

        var withBlankRecord = Path.Combine(scratch, "blank-records.csv");
        File.WriteAllText(withBlankRecord, "Label,Amount\r\n\r\nAfter gap,2");
        var blankTable = TableAnalysisSource.Open(withBlankRecord).Read("CSV");
        Equal(true, blankTable.Rows[0].Cells[0].IsBlank, "Completely blank CSV records stay in the selection");
        Equal(3, blankTable.Rows[1].SourceRow, "Blank CSV records do not shift evidence row numbers");

        var rowsExport = Path.Combine(scratch, "export.csv");
        using (var writer = File.CreateText(rowsExport))
            table.WriteRows(writer, all);
        using (var reader = new TextFieldParser(rowsExport))
        {
            reader.SetDelimiters(",");
            Equal("Source row|Team|Amount|Note", string.Join('|', reader.ReadFields()!), "CSV export opens in an independent CSV parser");
            Equal("2|Blue|4|a, b", string.Join('|', reader.ReadFields()!), "CSV export preserves commas inside cells");
            Equal("multi\r\nline", reader.ReadFields()![3], "CSV export preserves a quoted newline");
            Equal("'=1+1", reader.ReadFields()![3], "Text intended for spreadsheet display cannot activate a formula");
        }

        var summaryExport = Path.Combine(scratch, "summary.csv");
        using (var writer = File.CreateText(summaryExport))
            TableAnalysisData.WriteSummary(writer, all);
        using (var reader = new TextFieldParser(summaryExport))
        {
            reader.SetDelimiters(",");
            Equal("Kind|Group|Rows|Numeric values|Total", string.Join('|', reader.ReadFields()!), "Summary CSV has a stable schema");
            Equal("Group|Blue|2|2|11", string.Join('|', reader.ReadFields()!), "Summary CSV contains the computed group");
        }

        Exception? chartError = null;
        var chartThread = new Thread(() =>
        {
            try
            {
                var path = Path.Combine(scratch, "chart.png");
                using (var output = File.Create(path))
                    TableAnalysisView.WriteChart(output, all.Chart, all.ChartTitle, table.Provenance);
                using var input = File.OpenRead(path);
                var decoded = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Equal(850, decoded.Frames.Single().PixelWidth, "The export decodes as a full-size PNG");
                if (decoded.Frames.Single().PixelHeight < 100)
                    throw new InvalidOperationException("The decoded chart has no room for its groups.");
            }
            catch (Exception error)
            {
                chartError = error;
            }
        });
        chartThread.SetApartmentState(ApartmentState.STA);
        chartThread.Start();
        if (!chartThread.Join(TimeSpan.FromSeconds(20)))
            throw new TimeoutException("PNG verification did not finish.");
        if (chartError is not null)
            throw new InvalidOperationException("PNG verification failed.", chartError);
    }

    private static void CheckWorkbook(string scratch)
    {
        var snapshot = Path.Combine(scratch, "book.xlsx");
        using (var stream = File.Create(snapshot))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            Write(archive, "xl/workbook.xml", """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Other" sheetId="1" r:id="rId1"/><sheet name="Sales report" sheetId="2" r:id="rId2"/></sheets>
                </workbook>
                """);
            Write(archive, "xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="/xl/worksheets/sheet2.xml"/>
                  <Relationship Id="rId3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/externalLink" Target="https://example.invalid/book.xlsx" TargetMode="External"/>
                </Relationships>
                """);
            Write(archive, "xl/worksheets/sheet1.xml", """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData/></worksheet>
                """);
            Write(archive, "xl/sharedStrings.xml", """
                <sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><r><t>North</t></r><r><t> region</t></r></si></sst>
                """);
            Write(archive, "xl/worksheets/sheet2.xml", """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <sheetData>
                  <row r="3"><c r="B3" t="inlineStr"><is><t>Region</t></is></c><c r="D3" t="inlineStr"><is><t>Total</t></is></c></row>
                    <row r="5"><c r="B5" t="s"><v>0</v></c><c r="C5" s="1"><v>46000</v></c><c r="D5"><f>2+5</f><v>7</v></c></row>
                    <row r="6"><c r="D6"><f>[1]external!A1</f></c></row>
                  </sheetData>
                </worksheet>
                """);
            Write(archive, "xl/styles.xml", """
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <cellXfs count="2"><xf numFmtId="0"/><xf numFmtId="14" applyNumberFormat="1"/></cellXfs>
                </styleSheet>
                """);
        }
        var source = TableAnalysisSource.Open(snapshot, "December.xlsx");
        Equal("Other|Sales report", string.Join('|', source.Sheets), "Workbook retains names and source order");
        var table = source.Read("Sales report", "B3:D6");
        Equal("December.xlsx · Sales report!B3:D6", table.Provenance, "Workbook identifies the exact sheet and selected range");
        Equal("C", table.Columns[1].SourceLabel, "Sparse columns retain their Excel addresses");
        Equal(4, table.Rows[0].SourceRow, "Sparse rows retain their Excel addresses");
        Equal("North region", table.Rows[1].Cells[0].Text, "Shared rich text preserves its visible value");
        Equal("2025-12-09", table.Rows[1].Cells[1].Text, "Date-formatted serials display their calendar value");
        Equal("Date", table.Profile()[1].Type, "A date cell is profiled separately from a numeric amount");
        Equal("7", table.Rows[1].Cells[2].Text, "Cached numeric formula values are readable");
        Equal(true, table.Rows[1].Cells[2].IsFormula, "Cached formula values remain identified");
        Equal("", table.Rows[2].Cells[2].Text, "A formula without a cache contributes no value");
        Equal(true, table.Rows[2].Cells[2].IsFormula, "A missing formula cache remains identified");
        Equal(7m, table.Analyze(null, null, 2).Totals.Sum, "Only cached numeric values contribute to totals");
    }

    private static void Write(ZipArchive archive, string path, string contents)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open());
        writer.Write(contents);
    }

    private static void Equal<T>(T expected, T actual, string behavior)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{behavior}. Expected {expected}; received {actual}.");
    }
}
