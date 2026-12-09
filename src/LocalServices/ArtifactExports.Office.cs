using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace Arcanum.LocalServices;

public static partial class ArtifactExports
{
    private static readonly XNamespace PackageTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Relationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace SheetDrawing = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Chart = "http://schemas.openxmlformats.org/drawingml/2006/chart";

    public static void WriteOffice(string path, OfficeDraft draft, bool totals = true, bool chart = true)
    {
        var presentation = draft.Kind == OfficeDraftKind.Presentation;
        var expected = presentation ? ".pptx" : ".xlsx";
        if (!Path.GetExtension(path).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Save this artifact with the {expected} extension.", nameof(path));
        WriteAtomically(path, staged =>
        {
            using var package = ZipFile.Open(staged, ZipArchiveMode.Create);
            if (presentation)
                WritePresentation(package, draft);
            else
                WriteWorkbook(package, draft, totals, chart);
        });
    }

    private static XElement OfficeTypes(IEnumerable<(string Part, string Type)> parts) =>
        new(PackageTypes + "Types",
            new XElement(PackageTypes + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(PackageTypes + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            parts.Select(part => new XElement(PackageTypes + "Override", new XAttribute("PartName", "/" + part.Part),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument." + part.Type + "+xml"))));

    private static XElement OfficeRelationships(params (int Id, string Kind, string Target)[] parts) =>
        new(PackageRelationships + "Relationships", parts.Select(part =>
            new XElement(PackageRelationships + "Relationship", new XAttribute("Id", $"rId{part.Id}"),
                new XAttribute("Type", Relationship.NamespaceName + "/" + part.Kind), new XAttribute("Target", part.Target))));

    private static XAttribute Link(int id) => new(Relationship + "id", $"rId{id}");
    private static XElement DrawingColor(string rgb) => new(Drawing + "srgbClr", new XAttribute("val", rgb));
    private static XElement Value(XNamespace ns, string name, object value) => new(ns + name, new XAttribute("val", value));
    private static XElement Solid(string rgb) => new(Drawing + "solidFill", DrawingColor(rgb));

    private static string ColumnAddress(int zeroBased)
    {
        var address = "";
        for (var column = zeroBased + 1; column > 0; column = (column - 1) / 26)
            address = (char)('A' + (column - 1) % 26) + address;
        return address;
    }

    private static void WriteWorkbook(ZipArchive package, OfficeDraft draft, bool totals, bool chart)
    {
        var s = Spreadsheet;
        var numeric = draft.NumericColumns;
        var label = Enumerable.Range(0, draft.Columns.Count).FirstOrDefault(column => !numeric.Contains(column), -1);
        var chartColumn = chart && draft.CanChart ? numeric[0] : -1;
        var parts = new List<(string Part, string Type)>
        {
            ("xl/workbook.xml", "spreadsheetml.sheet.main"),
            ("xl/worksheets/sheet1.xml", "spreadsheetml.worksheet"),
            ("xl/styles.xml", "spreadsheetml.styles")
        };
        if (chartColumn >= 0)
        {
            parts.Add(("xl/drawings/drawing1.xml", "drawing"));
            parts.Add(("xl/charts/chart1.xml", "drawingml.chart"));
        }
        WriteXmlPart(package, "[Content_Types].xml", OfficeTypes(parts));
        WriteXmlPart(package, "_rels/.rels", OfficeRelationships((1, "officeDocument", "xl/workbook.xml")));
        WriteXmlPart(package, "xl/_rels/workbook.xml.rels", OfficeRelationships((1, "worksheet", "worksheets/sheet1.xml"), (2, "styles", "styles.xml")));
        WriteXmlPart(package, "xl/workbook.xml", new XElement(s + "workbook",
            new XElement(s + "bookViews", new XElement(s + "workbookView")),
            new XElement(s + "sheets", new XElement(s + "sheet", new XAttribute("name", "Data"), new XAttribute("sheetId", 1), Link(1))),
            new XElement(s + "calcPr", new XAttribute("fullCalcOnLoad", 1))));
        WriteXmlPart(package, "xl/styles.xml", WorkbookStyles());

        var data = new XElement(s + "sheetData",
            Row(1, draft.Columns.Select((header, column) => Cell(column, 1, new(header, TableCellKind.Text), 1))),
            draft.Rows.Select((row, i) => Row(i + 2, row.Select((cell, column) => Cell(column, i + 2, cell, 0)))));
        var last = draft.Rows.Count + 1;
        if (totals && numeric.Count > 0)
        {
            data.Add(Row(last + 1, Enumerable.Range(0, draft.Columns.Count).Select(column =>
            {
                if (!numeric.Contains(column))
                    return Cell(column, last + 1, new(column == label ? "Total" : "", TableCellKind.Text), 2);
                var letter = ColumnAddress(column);
                var sum = draft.Rows.Where(row => row[column].Kind == TableCellKind.Number)
                    .Sum(row => double.Parse(row[column].Value, CultureInfo.InvariantCulture));
                return new XElement(s + "c", new XAttribute("r", $"{letter}{last + 1}"), new XAttribute("s", 2),
                    new XElement(s + "f", $"SUM({letter}2:{letter}{last})"),
                    new XElement(s + "v", sum.ToString("R", CultureInfo.InvariantCulture)));
            })));
        }
        var sheet = new XElement(s + "worksheet",
            new XElement(s + "sheetViews", new XElement(s + "sheetView", new XAttribute("workbookViewId", 0),
                new XElement(s + "pane", new XAttribute("ySplit", 1), new XAttribute("topLeftCell", "A2"),
                    new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))),
            new XElement(s + "cols", draft.Columns.Select((name, i) => new XElement(s + "col",
                new XAttribute("min", i + 1), new XAttribute("max", i + 1),
                new XAttribute("width", Math.Clamp(Math.Max(name.Length, draft.Rows.Max(row => row[i].Value.Length)) + 3, 13, 44)),
                new XAttribute("customWidth", 1)))),
            data, new XElement(s + "autoFilter", new XAttribute("ref", $"A1:{ColumnAddress(draft.Columns.Count - 1)}{last}")));
        if (chartColumn >= 0)
        {
            sheet.Add(new XElement(s + "drawing", Link(1)));
            WriteWorkbookChart(package, draft, label, chartColumn);
        }
        WriteXmlPart(package, "xl/worksheets/sheet1.xml", sheet);

        XElement Row(int row, IEnumerable<XElement> cells) => new(s + "row", new XAttribute("r", row), cells);
        XElement Cell(int col, int row, OfficeCell cell, int style)
        {
            var address = ColumnAddress(col) + row.ToString(CultureInfo.InvariantCulture);
            return new XElement(s + "c", new XAttribute("r", address), new XAttribute("s", style),
                cell.Kind == TableCellKind.Number ? new XElement(s + "v", cell.Value)
                : cell.Kind == TableCellKind.Boolean ? new object[] { new XAttribute("t", "b"), new XElement(s + "v", cell.Value) }
                : new object[] { new XAttribute("t", "inlineStr"), new XElement(s + "is",
                    new XElement(s + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), XmlText(cell.Value))) });
        }
    }

    private static XElement WorkbookStyles()
    {
        var s = Spreadsheet;
        XElement Font(bool bold, string color) => new(s + "font", bold ? new XElement(s + "b") : null,
            Value(s, "sz", 11), new XElement(s + "color", new XAttribute("rgb", color)), Value(s, "name", "Aptos"));
        XElement Fill(string pattern, string? rgb = null) => new(s + "fill",
            new XElement(s + "patternFill", new XAttribute("patternType", pattern),
                rgb is null ? null : new XElement(s + "fgColor", new XAttribute("rgb", rgb)),
                rgb is null ? null : new XElement(s + "bgColor", new XAttribute("indexed", 64))));
        XElement Style(int font, int fill, bool baseStyle = false) => new(s + "xf", new XAttribute("numFmtId", 0),
            new XAttribute("fontId", font), new XAttribute("fillId", fill), new XAttribute("borderId", 0),
            baseStyle ? null : new XAttribute("xfId", 0),
            font == 0 ? null : new XAttribute("applyFont", 1), fill == 0 ? null : new XAttribute("applyFill", 1));
        return new(s + "styleSheet",
            new XElement(s + "fonts", new XAttribute("count", 3), Font(false, "FF172337"), Font(true, "FFFFFFFF"), Font(true, "FF172337")),
            new XElement(s + "fills", new XAttribute("count", 4), Fill("none"), Fill("gray125"), Fill("solid", "FF244D73"), Fill("solid", "FFE0EEF4")),
            new XElement(s + "borders", new XAttribute("count", 1),
                new XElement(s + "border", new XElement(s + "left"), new XElement(s + "right"), new XElement(s + "top"),
                    new XElement(s + "bottom"), new XElement(s + "diagonal"))),
            new XElement(s + "cellStyleXfs", new XAttribute("count", 1), Style(0, 0, baseStyle: true)),
            new XElement(s + "cellXfs", new XAttribute("count", 3), Style(0, 0), Style(1, 2), Style(2, 3)),
            new XElement(s + "cellStyles", new XAttribute("count", 1), new XElement(s + "cellStyle",
                new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0))));
    }

    private static void WriteWorkbookChart(ZipArchive package, OfficeDraft draft, int labels, int values)
    {
        var c = Chart;
        var a = Drawing;
        var xdr = SheetDrawing;
        WriteXmlPart(package, "xl/worksheets/_rels/sheet1.xml.rels", OfficeRelationships((1, "drawing", "../drawings/drawing1.xml")));
        WriteXmlPart(package, "xl/drawings/_rels/drawing1.xml.rels", OfficeRelationships((1, "chart", "../charts/chart1.xml")));
        WriteXmlPart(package, "xl/drawings/drawing1.xml", new XElement(xdr + "wsDr",
            new XElement(xdr + "twoCellAnchor", Corner("from", draft.Columns.Count + 1, 1),
                Corner("to", draft.Columns.Count + 9, 18), new XElement(xdr + "graphicFrame", new XAttribute("macro", ""),
                    new XElement(xdr + "nvGraphicFramePr", new XElement(xdr + "cNvPr", new XAttribute("id", 2),
                        new XAttribute("name", "Editable column chart")), new XElement(xdr + "cNvGraphicFramePr")),
                    new XElement(xdr + "xfrm", new XElement(a + "off", new XAttribute("x", 0), new XAttribute("y", 0)),
                        new XElement(a + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
                    new XElement(a + "graphic", new XElement(a + "graphicData", new XAttribute("uri", c.NamespaceName),
                        new XElement(c + "chart", Link(1))))), new XElement(xdr + "clientData"))));

        var last = draft.Rows.Count + 1;
        var labelAddress = ColumnAddress(labels);
        var valueAddress = ColumnAddress(values);
        const int catId = 487501;
        const int valId = 487502;
        var series = new XElement(c + "ser", Value(c, "idx", 0), Value(c, "order", 0),
            new XElement(c + "tx", new XElement(c + "v", XmlText(draft.Columns[values]))),
            new XElement(c + "spPr", Solid("278486")),
            new XElement(c + "cat", new XElement(c + "strRef", new XElement(c + "f", $"Data!${labelAddress}$2:${labelAddress}${last}"),
                new XElement(c + "strCache", Value(c, "ptCount", draft.Rows.Count),
                    draft.Rows.Select((row, i) => Point(i, row[labels].Value))))),
            new XElement(c + "val", new XElement(c + "numRef", new XElement(c + "f", $"Data!${valueAddress}$2:${valueAddress}${last}"),
                new XElement(c + "numCache", new XElement(c + "formatCode", "General"), Value(c, "ptCount", draft.Rows.Count),
                    draft.Rows.Select((row, i) => row[values].Value.Length == 0 ? null : Point(i, row[values].Value))))));
        WriteXmlPart(package, "xl/charts/chart1.xml", new XElement(c + "chartSpace",
            new XElement(c + "chart", new XElement(c + "title",
                new XElement(c + "tx", new XElement(c + "rich", new XElement(a + "bodyPr"), new XElement(a + "lstStyle"),
                    new XElement(a + "p", new XElement(a + "r", new XElement(a + "t", XmlText(draft.Columns[values]))))))),
                new XElement(c + "plotArea", new XElement(c + "layout"),
                    new XElement(c + "barChart", Value(c, "barDir", "col"), Value(c, "grouping", "clustered"),
                        series, Value(c, "axId", catId), Value(c, "axId", valId)),
                    Axis("catAx", catId, valId, "b"), Axis("valAx", valId, catId, "l")),
                Value(c, "plotVisOnly", 1), Value(c, "dispBlanksAs", "gap"))));

        XElement Point(int index, string text) => new(c + "pt", new XAttribute("idx", index), new XElement(c + "v", XmlText(text)));
        XElement Corner(string name, int col, int row) => new(xdr + name, new XElement(xdr + "col", col),
            new XElement(xdr + "colOff", 0), new XElement(xdr + "row", row), new XElement(xdr + "rowOff", 0));
        XElement Axis(string name, int id, int cross, string position) => new(c + name, Value(c, "axId", id),
            new XElement(c + "scaling", Value(c, "orientation", "minMax")), Value(c, "axPos", position),
            name == "valAx" ? new XElement(c + "majorGridlines") : null, Value(c, "crossAx", cross),
            Value(c, "crosses", "autoZero"), name == "catAx" ? Value(c, "lblAlgn", "ctr") : Value(c, "crossBetween", "between"));
    }
}

