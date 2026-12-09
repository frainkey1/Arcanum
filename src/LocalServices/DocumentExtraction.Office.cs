using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Arcanum.LocalServices;

public static partial class DocumentExtraction
{
    private const long MaxOfficeContainerBytes = 256L * 1024 * 1024;
    private const int MaxOfficePartCharacters = 8 * 1024 * 1024;
    private const int MaxOfficePartBytes = 16 * 1024 * 1024;
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace StrictRelationships = "http://purl.oclc.org/ooxml/officeDocument/relationships";

    private static void ReadOffice(Stream stream, string extension, PassageCollector passages)
    {
        Span<byte> magic = stackalloc byte[8];
        var headerLength = stream.ReadAtLeast(magic, magic.Length, false);
        stream.Position = 0;
        if (headerLength == 8 && magic.SequenceEqual(new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }))
            throw new InvalidDataException("This is an encrypted or legacy Office file. Save an unencrypted copy in the current format.");
        if (headerLength < 4 || !magic[..4].SequenceEqual("PK\u0003\u0004"u8))
            throw new InvalidDataException("This Office file is invalid. Open it in Office and save a fresh copy.");

        using var archive = OpenOfficeArchive(stream);
        if (archive.Entries.Count > 4_096)
            throw new InvalidDataException("This Office file contains too many internal parts.");
        var package = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var totalLength = 0L;
        foreach (var entry in archive.Entries)
        {
            passages.Token.ThrowIfCancellationRequested();
            if (entry.Length > MaxOfficeContainerBytes - totalLength)
                throw new InvalidDataException("This Office file expands beyond the 256 MiB limit.");
            totalLength += entry.Length;
            if (!package.TryAdd(entry.FullName, entry))
                throw new InvalidDataException("This Office file has duplicate internal parts.");
        }

        var relationships = ReadOfficeRelationships(package, "", passages.Token);
        var documentPath = relationships.Values.FirstOrDefault(relationship => relationship.Kind == "officeDocument")?.Path
            ?? throw new InvalidDataException("This Office file is missing its main document.");
        var root = ReadOfficeXml(package, documentPath, passages.Token);
        var expectedRoot = extension switch { ".docx" => "document", ".xlsx" => "workbook", _ => "presentation" };
        if (root.Name.LocalName != expectedRoot)
            throw new InvalidDataException($"This Office file does not match its {extension} extension.");

        switch (extension)
        {
            case ".docx":
                ReadWord(root, passages);
                break;
            case ".xlsx":
                ReadWorkbook(package, documentPath, root, passages);
                break;
            case ".pptx":
                ReadPresentation(package, documentPath, root, passages);
                break;
        }
    }

    private static ZipArchive OpenOfficeArchive(Stream stream)
    {
        ZipArchive? archive = null;
        try
        {
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            _ = archive.Entries;
            return archive;
        }
        catch (InvalidDataException error)
        {
            archive?.Dispose();
            throw new InvalidDataException("This Office file contains a damaged archive. Save a fresh copy and retry.", error);
        }
    }

    private static void ReadWord(XElement document, PassageCollector passages)
    {
        var ns = document.Name.Namespace;
        var body = document.Element(ns + "body") ?? throw new InvalidDataException("The Word document has no body.");
        string? section = null;
        var paragraphNumber = 0;
        foreach (var paragraph in body.Descendants(ns + "p"))
        {
            passages.Token.ThrowIfCancellationRequested();
            paragraphNumber++;
            var properties = paragraph.Element(ns + "pPr");
            var style = (string?)properties?.Element(ns + "pStyle")?.Attribute(ns + "val");
            var isHeading = style?.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) == true
                || properties?.Element(ns + "outlineLvl") is not null;
            var text = new StringBuilder();
            foreach (var element in paragraph.Descendants())
            {
                if (element.Name == ns + "t") text.Append(element.Value);
                else if (element.Name == ns + "tab") text.Append('\t');
                else if (element.Name == ns + "br" || element.Name == ns + "cr") text.Append('\n');
            }
            if (isHeading && text.Length > 0) section = text.ToString(0, Math.Min(text.Length, 200));
            var locator = section is null ? $"Paragraph {paragraphNumber}" : $"{section} · Paragraph {paragraphNumber}";
            passages.Add(locator, text.ToString());
        }
    }

    private static void ReadWorkbook(Dictionary<string, ZipArchiveEntry> package, string path, XElement workbook,
        PassageCollector passages)
    {
        var ns = workbook.Name.Namespace;
        var relationships = ReadOfficeRelationships(package, path, passages.Token);
        var stringsPart = relationships.Values.FirstOrDefault(relationship => relationship.Kind == "sharedStrings");
        var sharedStrings = stringsPart is null ? [] : ReadOfficeXml(package, stringsPart.Path, passages.Token)
            .Elements(ns + "si").Select(value => SpreadsheetText(value, ns)).ToArray();
        var worksheetPaths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var sheet in workbook.Element(ns + "sheets")?.Elements(ns + "sheet") ?? [])
        {
            passages.Token.ThrowIfCancellationRequested();
            var name = (string?)sheet.Attribute("name") ?? "Sheet";
            var relationship = OfficeRelationshipId(sheet);
            if (!relationships.TryGetValue(relationship, out var target))
                throw new InvalidDataException($"The workbook is missing the internal data for sheet {name}.");
            if (target.Kind != "worksheet") continue;
            if (!worksheetPaths.Add(target.Path))
                throw new InvalidDataException("The workbook contains duplicate references to the same worksheet.");
            var worksheet = ReadOfficeXml(package, target.Path, passages.Token);
            var rowNumber = 0;
            foreach (var row in worksheet.Element(ns + "sheetData")?.Elements(ns + "row") ?? [])
            {
                passages.Token.ThrowIfCancellationRequested();
                var rowReference = (string?)row.Attribute("r");
                if (rowReference is null) rowNumber++;
                else if (!int.TryParse(rowReference, NumberStyles.None, CultureInfo.InvariantCulture, out rowNumber))
                    throw new InvalidDataException("The workbook contains an invalid row reference.");
                if (rowNumber is < 1 or > 1_048_576)
                    throw new InvalidDataException("The workbook contains an invalid row reference.");
                var column = 0;
                var text = new StringBuilder();
                string? firstCell = null;
                string? lastCell = null;
                foreach (var cell in row.Elements(ns + "c"))
                {
                    var address = (string?)cell.Attribute("r");
                    column = address is null ? column + 1 : SpreadsheetColumn(address);
                    if (column is < 1 or > 16_384)
                        throw new InvalidDataException("The workbook contains an invalid cell reference.");
                    address ??= $"{SpreadsheetColumnName(column)}{rowNumber.ToString(CultureInfo.InvariantCulture)}";
                    var textValue = (string?)cell.Element(ns + "v");
                    var type = (string?)cell.Attribute("t");
                    if (type == "inlineStr" && cell.Element(ns + "is") is { } inline)
                        textValue = SpreadsheetText(inline, ns);
                    else if (type == "s")
                    {
                        if (!int.TryParse(textValue, CultureInfo.InvariantCulture, out var index)
                            || index < 0 || index >= sharedStrings.Length)
                            throw new InvalidDataException("The workbook contains an invalid shared text reference.");
                        textValue = sharedStrings[index];
                    }
                    else if (type == "b") textValue = textValue switch { "1" => "TRUE", "0" => "FALSE", _ => textValue };
                    else if (string.IsNullOrEmpty(textValue) && cell.Element(ns + "f") is { } formula) textValue = "=" + formula.Value;
                    if (string.IsNullOrWhiteSpace(textValue)) continue;

                    firstCell ??= address;
                    lastCell = address;
                    if (textValue.Length > MaxExtractedCharacters - text.Length)
                        throw new InvalidDataException("A workbook row exceeds the extraction limit.");
                    if (text.Length > 0) text.Append(" | ");
                    text.Append(address).Append(": ").Append(textValue);
                }
                if (firstCell is null) continue;
                var range = firstCell == lastCell ? firstCell : $"{firstCell}:{lastCell}";
                passages.Add($"{name} · {range}", text.ToString());
            }
        }
    }

    private static string SpreadsheetText(XElement element, XNamespace ns) =>
        string.Concat(element.Elements(ns + "t").Concat(element.Elements(ns + "r").Elements(ns + "t")).Select(text => text.Value));

    private static int SpreadsheetColumn(string address)
    {
        var column = 0;
        var index = 0;
        while (index < address.Length && index < 3 && address[index] is >= 'A' and <= 'Z')
            column = column * 26 + address[index++] - 'A' + 1;
        return index > 0 && index < address.Length && address.AsSpan(index).IndexOfAnyExceptInRange('0', '9') < 0 ? column : 0;
    }

    private static string SpreadsheetColumnName(int column)
    {
        Span<char> name = stackalloc char[3];
        var start = name.Length;
        while (column > 0)
        {
            name[--start] = (char)('A' + (column - 1) % 26);
            column = (column - 1) / 26;
        }
        return new string(name[start..]);
    }

    private static void ReadPresentation(Dictionary<string, ZipArchiveEntry> package, string path,
        XElement presentation, PassageCollector passages)
    {
        var ns = presentation.Name.Namespace;
        XNamespace drawing = ns.NamespaceName.StartsWith("http://purl.oclc.org/", StringComparison.Ordinal)
            ? "http://purl.oclc.org/ooxml/drawingml/main"
            : "http://schemas.openxmlformats.org/drawingml/2006/main";
        var relationships = ReadOfficeRelationships(package, path, passages.Token);
        var slidePaths = new HashSet<string>(StringComparer.Ordinal);
        var slideNumber = 0;
        foreach (var slideId in presentation.Element(ns + "sldIdLst")?.Elements(ns + "sldId") ?? [])
        {
            passages.Token.ThrowIfCancellationRequested();
            slideNumber++;
            if (!relationships.TryGetValue(OfficeRelationshipId(slideId), out var target) || target.Kind != "slide")
                throw new InvalidDataException($"The presentation is missing slide {slideNumber}.");
            if (!slidePaths.Add(target.Path))
                throw new InvalidDataException("The presentation contains duplicate references to the same slide.");
            var slide = ReadOfficeXml(package, target.Path, passages.Token);
            var lines = slide.Descendants(drawing + "p")
                .Select(paragraph => string.Concat(paragraph.Descendants(drawing + "t").Select(text => text.Value)));
            passages.Add($"Slide {slideNumber}", string.Join('\n', lines));
        }
    }

    private static XElement ReadOfficeXml(Dictionary<string, ZipArchiveEntry> package, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!package.TryGetValue(path, out var entry))
            throw new InvalidDataException("This Office file is missing a required internal part.");
        if (entry.Length > MaxOfficePartBytes)
            throw new InvalidDataException("This Office file contains an oversized XML part.");
        var content = new byte[(int)entry.Length];
        using (var compressed = entry.Open())
        {
            try { compressed.ReadExactly(content); }
            catch (EndOfStreamException error)
            {
                throw new InvalidDataException("This Office file contains a damaged internal part.", error);
            }
            if (compressed.ReadByte() != -1)
                throw new InvalidDataException("An Office part expands beyond its declared size.");
        }
        using var stream = new MemoryStream(content, writable: false);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxOfficePartCharacters
        };
        using (var validation = XmlReader.Create(stream, settings))
        {
            while (validation.Read())
            {
                token.ThrowIfCancellationRequested();
                if (validation.Depth > 128)
                    throw new InvalidDataException("This Office file contains excessively nested XML.");
            }
        }
        stream.Position = 0;
        using var reader = XmlReader.Create(stream, settings);
        return XDocument.Load(reader).Root ?? throw new InvalidDataException("This Office file contains empty XML.");
    }

    private static Dictionary<string, OfficeRelationship> ReadOfficeRelationships(Dictionary<string, ZipArchiveEntry> package,
        string ownerPath, CancellationToken token)
    {
        var slash = ownerPath.LastIndexOf('/');
        var directory = ownerPath[..(slash + 1)];
        var relationshipPath = directory + "_rels/" + ownerPath[(slash + 1)..] + ".rels";
        var relationships = new Dictionary<string, OfficeRelationship>(StringComparer.Ordinal);
        if (!package.ContainsKey(relationshipPath)) return relationships;

        foreach (var relation in ReadOfficeXml(package, relationshipPath, token).Elements(PackageRelationships + "Relationship"))
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals((string?)relation.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)) continue;
            var target = (string?)relation.Attribute("Target");
            var type = (string?)relation.Attribute("Type");
            var id = (string?)relation.Attribute("Id");
            if (id is null || type is null || target is null) continue;
            var kind = type[(type.LastIndexOf('/') + 1)..];
            if (kind is not ("officeDocument" or "worksheet" or "chartsheet" or "dialogsheet" or "sharedStrings" or "slide")) continue;
            target = ResolveOfficeTarget(directory, target);
            if (!relationships.TryAdd(id, new OfficeRelationship(kind, target)))
                throw new InvalidDataException("This Office file contains duplicate internal links.");
        }
        return relationships;
    }

    private static string ResolveOfficeTarget(string directory, string target)
    {
        var segments = new List<string>();
        var path = target.StartsWith('/') ? target[1..] : directory + target;
        foreach (var raw in path.Split('/'))
        {
            var segment = Uri.UnescapeDataString(raw);
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == ".." && segments.Count > 0)
                segments.RemoveAt(segments.Count - 1);
            else if (segment == ".." || segment.AsSpan().IndexOfAny(':', '/', '\\') >= 0)
                throw new InvalidDataException("This Office file contains an invalid internal link.");
            else segments.Add(segment);
        }
        return string.Join('/', segments);
    }

    private static string OfficeRelationshipId(XElement element) =>
        (string?)element.Attribute(OfficeRelationships + "id") ?? (string?)element.Attribute(StrictRelationships + "id") ?? "";

    private sealed record OfficeRelationship(string Kind, string Path);
}
