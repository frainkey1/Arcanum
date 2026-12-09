using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Arcanum.LocalServices;

internal static class DocumentExtractionChecks
{
    private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static async Task RunAsync(string directory)
    {
        var fixtures = Directory.CreateDirectory(Path.Combine(directory, "document-extraction")).FullName;
        await CheckTextAsync(fixtures);
        await CheckOfficeAsync(fixtures);
        await CheckPdfAsync(fixtures);
        await CheckLimitsAsync(fixtures);
    }

    private static async Task CheckTextAsync(string directory)
    {
        await CheckTextFileAsync(directory, "a.txt", "Local cedar lantern", ("Line 1", "Local cedar lantern"));
        await CheckTextFileAsync(directory, "a.md", "# Orchard\n\nThe apricot harvest\n\nStorage\n-------\n\nUse cold air",
            ("Orchard", "apricot harvest"), ("Storage", "Use cold air"));
        var html = await CheckTextFileAsync(directory, "a.html", """
            <!doctype html><head><link href="https://example.invalid" rel="stylesheet">
            <style>hidden marker</style><title>Hidden title</title></head><body>
            <h2 data-value="1 > 0">Site title</h2><!-- hidden marker --><p>Apricot &amp; pear.</p>
            <script src="https://example.invalid">hidden marker</script>
            <div hidden>hidden marker</div><iframe src="https://example.invalid">hidden marker</iframe>
            </body>
            """, ("Site title", "Apricot & pear"));
        Require(html.All(p => !p.Text.Contains("hidden marker", StringComparison.OrdinalIgnoreCase)
            && !p.Text.Contains("Hidden title", StringComparison.OrdinalIgnoreCase)), "Saved HTML must ignore scripts, styles, comments and hidden content.");
        await CheckTextFileAsync(directory, "a.csv", "Name,Description\r\n\r\nPear,\"multiline\r\nrow, with a quote \"\"here\"\"\"\r\n",
            ("Row 3", "row, with a quote \"here\""));
        await CheckTextFileAsync(directory, "a.json", """{"a/b":[{"note":"ripe fig"}]}""", ("/a~1b/0/note", "ripe fig"));
    }

    private static async Task CheckOfficeAsync(string directory)
    {
        var word = Path.Combine(directory, "a.docx");
        CreateOffice(word, "word/document.xml", "wordprocessingml.document.main+xml", new()
        {
            ["word/document.xml"] = """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Orchard inventory</w:t></w:r></w:p>
                <w:tbl><w:tr><w:tc><w:p><w:r><w:t>damson plum</w:t></w:r></w:p></w:tc></w:tr></w:tbl>
                </w:body></w:document>
                """
        });
        await CheckPassagesAsync(word, ("Orchard inventory", "damson plum"));

        var workbook = Path.Combine(directory, "a.xlsx");
        CreateOffice(workbook, "xl/workbook.xml", "spreadsheetml.sheet.main+xml", new()
        {
            ["xl/workbook.xml"] = $"""
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="{OfficeRelationships}">
                <sheets><sheet name="Stock" sheetId="1" r:id="rId7"/></sheets></workbook>
                """,
            ["xl/_rels/workbook.xml.rels"] = $"""
                <Relationships xmlns="{PackageRelationships}">
                <Relationship Id="rId7" Type="{OfficeRelationships}/worksheet" Target="worksheets/sheet2.xml"/>
                <Relationship Id="rId8" Type="{OfficeRelationships}/sharedStrings" Target="sharedStrings.xml"/></Relationships>
                """,
            ["xl/worksheets/sheet2.xml"] = """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <sheetData><row r="7"><c r="B7" t="s"><v>0</v></c><c r="D7"><v>27</v></c></row></sheetData></worksheet>
                """,
            ["xl/sharedStrings.xml"] = """
                <sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <si><r><t>silver</t></r><r><t xml:space="preserve"> pear</t></r></si></sst>
                """
        }, """
            <Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
            <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>
            """);
        await CheckPassagesAsync(workbook, ("Stock", "silver pear"), ("B7:D7", "27"));

        var slides = Path.Combine(directory, "a.pptx");
        var drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";
        CreateOffice(slides, "ppt/presentation.xml", "presentationml.presentation.main+xml", new()
        {
            ["ppt/presentation.xml"] = $"""
                <p:presentation xmlns:p="{presentation}" xmlns:r="{OfficeRelationships}">
                <p:sldIdLst><p:sldId id="257" r:id="rId9"/><p:sldId id="256" r:id="rId8"/></p:sldIdLst></p:presentation>
                """,
            ["ppt/_rels/presentation.xml.rels"] = $"""
                <Relationships xmlns="{PackageRelationships}">
                <Relationship Id="rId8" Type="{OfficeRelationships}/slide" Target="slides/slide1.xml"/>
                <Relationship Id="rId9" Type="{OfficeRelationships}/slide" Target="slides/slide3.xml"/></Relationships>
                """,
            ["ppt/slides/slide1.xml"] = Slide("Second story"),
            ["ppt/slides/slide3.xml"] = Slide("First story")
        }, """
            <Override PartName="/ppt/slides/slide1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
            <Override PartName="/ppt/slides/slide3.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
            """);
        await CheckPassagesAsync(slides, ("Slide 1", "First story"), ("Slide 2", "Second story"));

        string Slide(string content) => $"""
            <p:sld xmlns:p="{presentation}" xmlns:a="{drawing}"><p:cSld><p:spTree><p:sp>
            <p:txBody><a:p><a:r><a:t>{content}</a:t></a:r></a:p></p:txBody>
            </p:sp></p:spTree></p:cSld></p:sld>
            """;
    }

    private static async Task CheckPdfAsync(string directory)
    {
        var picture = Path.Combine(directory, "orchard's scan é.jpg");
        await MakeScanAsync(picture);
        await CheckPassagesAsync(picture, ("Image 1", "Green orchard"));

        var path = Path.Combine(directory, "mixed-source.pdf");
        const string pageText = "BT /F1 30 Tf 73 720 Td (Copper lantern) Tj ET\n";
        const string scanDrawing = "q 576 0 0 144 18 600 cm /Im1 Do Q\n";
        var image = Convert.ToHexString(await File.ReadAllBytesAsync(picture)) + ">\n";
        WritePdf(path,
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 6 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {pageText.Length} >>\nstream\n{pageText}endstream",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /XObject << /Im1 8 0 R >> >> /Contents 7 0 R >>",
            $"<< /Length {scanDrawing.Length} >>\nstream\n{scanDrawing}endstream",
            $"<< /Type /XObject /Subtype /Image /Width 800 /Height 200 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter [/ASCIIHexDecode /DCTDecode] /Length {image.Length} >>\nstream\n{image}endstream"
        ]);
        await CheckPassagesAsync(path, ("Page 1", "Copper lantern"), ("Page 2", "Green orchard"));
    }

    private static Task MakeScanAsync(string path)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var render = new Thread(() =>
        {
            try
            {
                var visual = new DrawingVisual();
                using (var drawing = visual.RenderOpen())
                {
                    drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, 800, 200));
                    drawing.DrawText(new FormattedText("Green orchard", CultureInfo.GetCultureInfo("en-US"),
                        FlowDirection.LeftToRight, new Typeface("Arial"), 57, Brushes.Black, 1), new Point(36, 55));
                }
                var bitmap = new RenderTargetBitmap(800, 200, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder = new JpegBitmapEncoder { QualityLevel = 95 };
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(path))
                    encoder.Save(output);
                finished.SetResult();
            }
            catch (Exception error) { finished.SetException(error); }
        }) { IsBackground = true };
        render.SetApartmentState(ApartmentState.STA);
        render.Start();
        return finished.Task;
    }

    private static void WritePdf(string path, IReadOnlyList<string> objects)
    {
        var document = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (var body in objects)
        {
            offsets.Add(document.Length);
            document.Append(CultureInfo.InvariantCulture, $"{offsets.Count} 0 obj\n{body}\nendobj\n");
        }
        var crossReference = document.Length;
        document.Append(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) document.Append(CultureInfo.InvariantCulture, $"{offset:0000000000} 00000 n \n");
        document.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{crossReference}\n%%EOF\n");
        File.WriteAllText(path, document.ToString(), Encoding.ASCII);
    }

    private static async Task CheckLimitsAsync(string directory)
    {
        var oversized = Path.Combine(directory, "large.txt");
        using (var file = File.Create(oversized)) file.SetLength(51 * 1024 * 1024);
        await MustRejectAsync(oversized, "50");

        var invalid = Path.Combine(directory, "invalid.json");
        await File.WriteAllTextAsync(invalid, "{");
        await MustRejectAsync(invalid, "JSON");

        var encrypted = Path.Combine(directory, "encrypted.docx");
        await File.WriteAllBytesAsync(encrypted, [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]);
        await MustRejectAsync(encrypted, "encrypted");

        var externalXml = Path.Combine(directory, "external.docx");
        CreateOffice(externalXml, "word/document.xml", "wordprocessingml.document.main+xml", new()
        {
            ["word/document.xml"] = """
                <!DOCTYPE document [<!ENTITY external SYSTEM "https://example.invalid/document">]>
                <document xmlns="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><body>&external;</body></document>
                """
        });
        await MustRejectAsync(externalXml, "XML");

        var invalidPdf = Path.Combine(directory, "invalid.pdf");
        await File.WriteAllTextAsync(invalidPdf, "Not a PDF");
        await MustRejectAsync(invalidPdf, "PDF is invalid");

        var blank = Path.Combine(directory, "blank.txt");
        await File.WriteAllTextAsync(blank, " \r\n\t");
        await MustRejectAsync(blank, "readable text");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await DocumentExtraction.ExtractAsync(Path.Combine(directory, "a.txt"), cancellation.Token);
            throw new InvalidOperationException("Cancellation must stop document extraction.");
        }
        catch (OperationCanceledException) { }
    }

    private static async Task MustRejectAsync(string path, string explanation)
    {
        try
        {
            await DocumentExtraction.ExtractAsync(path, CancellationToken.None);
            throw new InvalidOperationException($"Extraction accepted {Path.GetFileName(path)}.");
        }
        catch (InvalidDataException error) when (error.Message.Contains(explanation, StringComparison.OrdinalIgnoreCase)) { }
    }

    private static async Task<IReadOnlyList<ExtractedPassage>> CheckTextFileAsync(string directory, string filename, string content,
        params (string Locator, string Text)[] expectations)
    {
        var path = Path.Combine(directory, filename);
        await File.WriteAllTextAsync(path, content);
        return await CheckPassagesAsync(path, expectations);
    }

    private static async Task<IReadOnlyList<ExtractedPassage>> CheckPassagesAsync(string path,
        params (string Locator, string Text)[] expectations)
    {
        var passages = await DocumentExtraction.ExtractAsync(path, CancellationToken.None);
        foreach (var expected in expectations)
        {
            Require(passages.Any(p => p.Locator.Contains(expected.Locator, StringComparison.Ordinal)
                    && p.Text.Contains(expected.Text, StringComparison.OrdinalIgnoreCase)),
                $"{Path.GetExtension(path)} should include \"{expected.Text}\" at {expected.Locator}.");
        }
        return passages;
    }

    private static void CreateOffice(string path, string mainPart, string mainType, Dictionary<string, string> entries,
        string extraTypes = "")
    {
        entries["[Content_Types].xml"] = $"""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
            <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
            <Default Extension="xml" ContentType="application/xml"/>
            <Override PartName="/{mainPart}" ContentType="application/vnd.openxmlformats-officedocument.{mainType}"/>
            {extraTypes}</Types>
            """;
        entries["_rels/.rels"] = $"""
            <Relationships xmlns="{PackageRelationships}"><Relationship Id="rId1"
            Type="{OfficeRelationships}/officeDocument" Target="{mainPart}"/></Relationships>
            """;
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var output = new StreamWriter(archive.CreateEntry(entry.Key).Open(), Encoding.UTF8);
            output.Write(entry.Value);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
