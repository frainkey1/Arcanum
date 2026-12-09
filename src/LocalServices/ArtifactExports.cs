using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Arcanum.LocalServices;

public static partial class ArtifactExports
{
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly UTF8Encoding Utf8 = new(false);

    public static void Write(string path, string title, string content)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        switch (extension)
        {
            case ".md":
            case ".txt":
            case ".csv":
                WriteAtomically(path, staged => File.WriteAllText(staged, content, Utf8));
                break;
            case ".html":
            case ".htm":
                WriteAtomically(path, staged => File.WriteAllText(staged, ToHtml(title, content), Utf8));
                break;
            case ".docx":
                WriteAtomically(path, staged => WriteWordDocument(staged, title, content));
                break;
            default:
                throw new NotSupportedException($"The file extension '{extension}' is not an available artifact export format.");
        }
    }

    public static string ToHtml(string title, string content)
    {
        var escapedTitle = WebUtility.HtmlEncode(XmlText(title));
        var escapedContent = WebUtility.HtmlEncode(XmlText(content));
        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'" />
              <title>{{escapedTitle}}</title>
              <style>
                * { box-sizing: border-box; }
                body { margin: 2rem auto; padding: 0 1.25rem; max-width: 52rem; color: #20232a; background: white; font: 16px/1.55 'Segoe UI', sans-serif; }
                h1 { margin: 0 0 1rem; font-size: 1.65rem; line-height: 1.2; overflow-wrap: anywhere; }
                pre { margin: 0; white-space: pre-wrap; overflow-wrap: anywhere; font: inherit; tab-size: 4; }
                @media print { body { margin: 0; padding: 0; max-width: none; font-size: 11pt; } h1 { break-after: avoid; } }
              </style>
            </head>
            <body><h1>{{escapedTitle}}</h1><pre><span>{{escapedContent}}</span></pre></body>
            </html>
            """;
    }

    public static void WritePdf(string path, Stream renderedDocument)
    {
        Span<byte> header = stackalloc byte[5];
        renderedDocument.ReadExactly(header);
        if (!header.SequenceEqual("%PDF-"u8))
            throw new InvalidDataException("The preview did not produce a PDF document.");

        WriteAtomically(path, staged =>
        {
            using var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write);
            file.Write("%PDF-"u8);
            renderedDocument.CopyTo(file);
        });
    }

    private static void WriteAtomically(string path, Action<string> write)
    {
        var target = Path.GetFullPath(path);
        var staged = Path.Combine(Path.GetDirectoryName(target)!, $".arcanum-{Guid.NewGuid():N}.tmp");
        try
        {
            write(staged);
            File.Move(staged, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }
    }

    private static void WriteWordDocument(string path, string title, string content)
    {
        using var package = ZipFile.Open(path, ZipArchiveMode.Create);
        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        XNamespace relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        WriteXmlPart(package, "[Content_Types].xml", new XElement(types + "Types",
            new XElement(types + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(types + "Override", new XAttribute("PartName", "/word/document.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"))));
        WriteXmlPart(package, "_rels/.rels", new XElement(relationships + "Relationships",
            new XElement(relationships + "Relationship", new XAttribute("Id", "rId1"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                new XAttribute("Target", "word/document.xml"))));

        var body = new XElement(Word + "body", WordParagraph(title, heading: true),
            content.ReplaceLineEndings("\n").Split('\n').Select(line => WordParagraph(line)));
        WriteXmlPart(package, "word/document.xml", new XElement(Word + "document", new XAttribute(XNamespace.Xmlns + "w", Word), body));
    }

    private static XElement WordParagraph(string line, bool heading = false)
    {
        var paragraph = new XElement(Word + "p");
        if (heading)
            paragraph.Add(new XElement(Word + "pPr", new XElement(Word + "keepNext")));
        var run = new XElement(Word + "r");
        if (heading)
            run.Add(new XElement(Word + "rPr", new XElement(Word + "b"), new XElement(Word + "sz", new XAttribute(Word + "val", 34))));
        var parts = XmlText(line).Split('\t');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
                run.Add(new XElement(Word + "tab"));
            if (parts[i].Length > 0)
                run.Add(new XElement(Word + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), parts[i]));
        }
        if (run.HasElements)
            paragraph.Add(run);
        return paragraph;
    }

    private static void WriteXmlPart(ZipArchive package, string path, XElement root)
    {
        using var entry = package.CreateEntry(path).Open();
        using var writer = XmlWriter.Create(entry, new XmlWriterSettings { Encoding = Utf8 });
        new XDocument(root).Save(writer);
    }

    private static string XmlText(string text)
    {
        var sanitized = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
            sanitized.Append(rune.IsBmp && !XmlConvert.IsXmlChar((char)rune.Value) ? "\uFFFD" : rune.ToString());
        return sanitized.ToString();
    }
}
