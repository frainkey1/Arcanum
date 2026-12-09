using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record FileConversionOption(string Label, string Extension, string Description, bool Folder = false)
{
    public override string ToString() => Label;
}

public sealed partial class FileConversions
{
    private enum Route { Media, Archive, ExtractArchive, Table, Text, ExtractText, Ebook, PdfPages, Mesh }
    private sealed record Target(FileConversionOption Option, Route Route);
    private readonly string input;
    private readonly LocalMediaFiles? media;
    private LocalMediaInfo? mediaInfo;
    private readonly string? calibre;
    private readonly string? pdfRenderer;
    private readonly string? pdfInfo;
    private readonly IReadOnlyList<Target> targets;

    private const long TextLimit = 10 * 1024 * 1024;
    private const long ArchiveLimit = 2L * 1024 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> EbookInputs = new(StringComparer.Ordinal)
    {
        ".azw", ".azw3", ".azw4", ".cbz", ".cbr", ".cb7", ".cbc", ".chm", ".djvu", ".docx", ".epub", ".fb2", ".fbz",
        ".html", ".htm", ".htmlz", ".kepub", ".lit", ".lrf", ".mobi", ".odt", ".pdf", ".prc", ".pdb", ".pml", ".rb",
        ".rtf", ".snb", ".tcr", ".txt", ".txtz"
    };
    private static readonly string[] EbookOutputs =
    [
        ".epub", ".kepub", ".azw3", ".mobi", ".fb2", ".pdf", ".docx", ".rtf", ".htmlz", ".lit",
        ".lrf", ".pdb", ".pmlz", ".rb", ".snb", ".tcr", ".txt", ".txtz"
    ];
    private static readonly HashSet<string> EncodedMarkdown = new(StringComparer.Ordinal) { ".md", ".markdown", ".txt" };

    private FileConversions(string input, Func<LocalMediaFiles> getMedia, CancellationToken token, out Task setup)
    {
        this.input = Path.GetFullPath(input);
        var file = new FileInfo(this.input);
        if (!file.Exists || file.Length == 0)
            throw new InvalidDataException("Choose an existing, nonempty file.");

        var extension = file.Extension.ToLowerInvariant();
        calibre = FindTool("ebook-convert.exe", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Calibre2"));
        pdfRenderer = extension == ".pdf" ? FindTool("pdftoppm.exe") : null;
        pdfInfo = extension == ".pdf" ? FindTool("pdfinfo.exe") : null;
        var options = new List<Target>();
        targets = options;

        if (extension == ".zip")
        {
            Add("Extract ZIP to a folder", "", "Extracts the archive into a new folder.", Route.ExtractArchive, folder: true);
        }
        else
        {
            Add("ZIP archive", ".zip", "Packs the original file into a ZIP archive.", Route.Archive);
        }

        if (extension is ".csv" or ".tsv" or ".json" or ".xlsx")
        {
            foreach (var target in new[] { ".csv", ".tsv", ".json" }.Where(target => target != extension))
                Add($"{target[1..].ToUpperInvariant()} table", target,
                    extension == ".xlsx" ? "Exports values from the workbook’s first sheet. Formulas, charts, and formatting are left in the original."
                    : "Converts a table. JSON input needs an array of rows or consistently shaped objects.", Route.Table);
        }
        if (EncodedMarkdown.Contains(extension))
        {
            foreach (var target in new[] { ".txt", ".md", ".html", ".docx" }.Where(target => target != extension))
                Add(target.ToUpperInvariant(), target,
                    target is ".html" or ".docx" ? "Exports the text to a new document using Arcanum’s plain layout." : "Exports UTF-8 text.",
                    Route.Text);
        }
        else if (extension is ".pptx" or ".xlsx" or ".html" or ".htm" or ".docx" or ".pdf")
        {
            Add("Extract text", ".txt", "Exports readable text. PDF pages without a text layer use local OCR.", Route.ExtractText);
        }

        if (EbookInputs.Contains(extension) && calibre is not null)
        {
            foreach (var target in EbookOutputs.Where(target => target != extension))
            {
                if (target == ".txt" && options.Any(option => option.Option.Extension == target))
                    continue;
                Add($"{target[1..].ToUpperInvariant()} (Calibre)", target,
                    extension == ".pdf" ? "Reflows text from the PDF. Page layout may change."
                    : "Uses Calibre to convert the book or document. Formatting depends on the target format.", Route.Ebook);
            }
        }

        if (extension == ".pdf" && pdfRenderer is not null && pdfInfo is not null)
            Add("PDF pages as PNGs (.zip)", ".zip", "Renders every page at 144 DPI and packs the PNG files into a ZIP.", Route.PdfPages);

        if (extension is ".obj" or ".stl")
        {
            var target = extension == ".obj" ? ".stl" : ".obj";
            Add(target == ".stl" ? "STL geometry" : "OBJ geometry", target,
                "Converts static triangles in the original units. Materials and UVs are omitted.", Route.Mesh);
        }

        if (options.All(option => option.Route == Route.Archive))
        {
            try { media = getMedia(); }
            catch (InvalidOperationException) { }
        }

        setup = AddMediaOptionsAsync(token);

        void Add(string label, string ext, string note, Route route, bool folder = false) =>
            options.Add(new(new(label, ext, note, folder), route));

        async Task AddMediaOptionsAsync(CancellationToken cancellation)
        {
            if (media is null)
                return;
            try
            {
                mediaInfo = await media.InspectAsync(this.input, cancellation).ConfigureAwait(false);
            }
            catch (InvalidDataException) { return; }
            foreach (var ext in LocalMediaFiles.ConversionTargets(this.input, mediaInfo))
            {
                var note = mediaInfo.Image ? "Image conversion saves one frame."
                    : ext is ".wav" or ".mp3" or ".m4a" or ".flac" or ".ogg" or ".opus"
                        ? "Exports the first audio track."
                        : "Converts the video and audio. Use Subtitles to export captions.";
                if (ext is ".jpg" or ".bmp")
                    note += " Transparency may be lost.";
                Add(ext[1..].ToUpperInvariant(), ext, note, Route.Media);
            }
        }
    }

    public IReadOnlyList<FileConversionOption> Options => targets.Select(target => target.Option).ToArray();

    public static async Task<FileConversions> InspectAsync(string path, Func<LocalMediaFiles> getMedia, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var plan = new FileConversions(path, getMedia, token, out var setup);
        await setup.ConfigureAwait(false);
        return plan;
    }

    public async Task ConvertAsync(FileConversionOption choice, string output, CancellationToken token,
        IProgress<GenerationProgress>? progress = null)
    {
        var target = targets.FirstOrDefault(target => target.Option == choice)
            ?? throw new InvalidOperationException("Choose an available output format.");
        output = Path.GetFullPath(output);
        if (output.Equals(input, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose a different path to preserve the original file.");
        if (choice.Folder)
        {
            await Task.Run(() => ExtractArchive(output, token), token).ConfigureAwait(false);
            return;
        }
        if (!Path.GetExtension(output).Equals(choice.Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Save with the {choice.Extension} extension.");
        if (target.Route == Route.Media)
        {
            await media!.ConvertAsync(input, output, mediaInfo!, token, progress).ConfigureAwait(false);
            return;
        }

        var staging = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(output)!, $".arcanum-{Guid.NewGuid():N}"));
        try
        {
            var staged = Path.Combine(staging.FullName, "converted" + choice.Extension);
            switch (target.Route)
            {
                case Route.Archive:
                    await Task.Run(() => Pack(staged, [input], token), token).ConfigureAwait(false);
                    break;
                case Route.Table:
                    await Task.Run(() => ConvertTable(staged, choice.Extension, token), token).ConfigureAwait(false);
                    break;
                case Route.Text:
                    ArtifactExports.Write(staged, Path.GetFileNameWithoutExtension(input), await ReadTextAsync(token).ConfigureAwait(false));
                    break;
                case Route.ExtractText:
                    var text = await DocumentExtraction.ExtractAsync(input, token).ConfigureAwait(false);
                    await File.WriteAllTextAsync(staged, string.Join("\n\n", text.Select(passage => passage.Text)), Utf8, token)
                        .ConfigureAwait(false);
                    break;
                case Route.Ebook:
                    await RunToolAsync(calibre!, [input, staged], token).ConfigureAwait(false);
                    break;
                case Route.PdfPages:
                    await RenderPdfAsync(staged, staging.FullName, token).ConfigureAwait(false);
                    break;
                case Route.Mesh:
                    await Task.Run(() => StaticMeshFormats.Convert(input, staged, token), token).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException("This conversion is unavailable.");
            }
            token.ThrowIfCancellationRequested();
            if (new FileInfo(staged).Length == 0)
                throw new InvalidDataException("The converter produced an empty file.");
            File.Move(staged, output, overwrite: true);
        }
        finally { RemoveScratch(staging); }
    }

    private async Task<string> ReadTextAsync(CancellationToken token)
    {
        if (new FileInfo(input).Length > TextLimit)
            throw new InvalidDataException("Choose a text file of up to 10 MiB.");
        return await File.ReadAllTextAsync(input, Utf8, token).ConfigureAwait(false);
    }

    private void ConvertTable(string output, string extension, CancellationToken token)
    {
        if (new FileInfo(input).Length > TextLimit)
            throw new InvalidDataException("Choose a table file of up to 10 MiB.");
        string[][] rows;
        switch (Path.GetExtension(input).ToLowerInvariant())
        {
            case ".xlsx":
                var workbook = TableAnalysisSource.Open(input);
                var sheet = workbook.Sheets.FirstOrDefault() ?? throw new InvalidDataException("This workbook has no worksheets.");
                var table = workbook.Read(sheet, cancellationToken: token);
                rows = [table.Columns.Select(column => column.Name).ToArray(),
                    .. table.Rows.Select(row => row.Cells.Select(cell => cell.Text).ToArray())];
                break;
            case ".json":
                using (var json = JsonDocument.Parse(File.ReadAllBytes(input), new JsonDocumentOptions { MaxDepth = 16 }))
                    rows = ReadJsonTable(json.RootElement);
                break;
            default:
                using (var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: true))
                    rows = TableAnalysisSource.ReadCsvRecords(reader, 256, 100_000, token,
                        input.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',')
                        .Take(50_001).ToArray();
                break;
        }
        if (rows.Length is 0 or > 50_000 || rows[0].Length is 0 or > 256 ||
            rows.Any(row => row.Length != rows[0].Length))
            throw new InvalidDataException("Use a rectangular table of up to 50,000 rows and 256 columns.");
        if (extension == ".json")
        {
            using var stream = File.Create(output);
            JsonSerializer.Serialize(stream, rows);
            return;
        }
        var delimiter = extension == ".tsv" ? '\t' : ',';
        using var writer = new StreamWriter(output, append: false, Utf8);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            writer.WriteLine(string.Join(delimiter, row.Select(field => Escape(field, delimiter))));
        }
    }

    private static string[][] ReadJsonTable(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is 0 or > 49_999)
            throw new InvalidDataException("Choose a JSON array of rows or consistently shaped objects.");
        if (root[0].ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Array
                ? item.EnumerateArray().Select(CellText).ToArray()
                : throw new InvalidDataException("JSON rows must all be arrays.")).ToArray();
        if (root[0].ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("JSON rows must be objects or arrays.");
        var fields = root[0].EnumerateObject().Select(property => property.Name).ToArray();
        if (fields.Distinct(StringComparer.Ordinal).Count() != fields.Length)
            throw new InvalidDataException("JSON table headers must be unique.");
        return [fields, .. root.EnumerateArray().Select(row =>
        {
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != fields.Length ||
                fields.Any(field => !row.TryGetProperty(field, out _)))
                throw new InvalidDataException("Each JSON object must have the same fields.");
            return fields.Select(field => CellText(row.GetProperty(field))).ToArray();
        })];

        static string CellText(JsonElement cell) => cell.ValueKind switch
        {
            JsonValueKind.String => cell.GetString()!,
            JsonValueKind.Null => "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => cell.GetRawText(),
            _ => throw new InvalidDataException("Nested values cannot be represented as table cells.")
        };
    }

    private static string Escape(string field, char delimiter) =>
        field.IndexOfAny([delimiter, '"', '\r', '\n']) < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";

    private async Task RenderPdfAsync(string output, string folder, CancellationToken token)
    {
        var details = await RunToolAsync(pdfInfo!, [input], token).ConfigureAwait(false);
        var countText = Pages().Match(details).Groups[1].Value;
        if (!int.TryParse(countText, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 200)
            throw new InvalidDataException("Choose a readable PDF with up to 200 pages.");
        await RunToolAsync(pdfRenderer!, ["-r", "144", "-png", input, Path.Combine(folder, "page")], token).ConfigureAwait(false);
        var pages = Directory.GetFiles(folder, "page-*.png").Order(StringComparer.Ordinal).ToArray();
        if (pages.Length != count)
            throw new InvalidDataException("The PDF renderer did not return every page.");
        Pack(output, pages, token);
    }

    private static void Pack(string archive, string[] paths, CancellationToken token)
    {
        using var zip = ZipFile.Open(archive, ZipArchiveMode.Create);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.CreateEntry(Path.GetFileName(path), CompressionLevel.Optimal);
            using var read = File.OpenRead(path);
            using var write = entry.Open();
            Copy(read, write, long.MaxValue, token);
        }
    }

    private void ExtractArchive(string destination, CancellationToken token)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("Choose a new folder name for the extracted archive.");
        using var zip = ZipFile.OpenRead(input);
        if (zip.Entries.Count > 10_000)
            throw new InvalidDataException("The ZIP contains more than 10,000 entries.");
        var staging = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(destination)!, $".arcanum-{Guid.NewGuid():N}"));
        var budget = ArchiveLimit;
        try
        {
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                var parts = entry.FullName.Replace('\\', '/').TrimEnd('/').Split('/');
                if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
                        part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || DeviceName().IsMatch(part)) ||
                    ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                    throw new InvalidDataException("The ZIP contains a link or an unsafe file name.");
                var path = Path.Combine(staging.FullName, Path.Combine(parts));
                if (entry.Name.Length == 0)
                {
                    Directory.CreateDirectory(path);
                    continue;
                }
                if (entry.Length > budget)
                    throw new InvalidDataException("The ZIP expands beyond the 2 GiB limit.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var read = entry.Open();
                using var write = new FileStream(path, FileMode.CreateNew);
                budget -= Copy(read, write, budget, token);
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(staging.FullName, destination);
        }
        finally { RemoveScratch(staging); }
    }

    private static long Copy(Stream source, Stream target, long limit, CancellationToken token)
    {
        var buffer = new byte[65536];
        var written = 0L;
        int count;
        while ((count = source.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (written + count > limit)
                throw new InvalidDataException("The ZIP expands beyond the 2 GiB limit.");
            target.Write(buffer, 0, count);
            written += count;
        }
        return written;
    }

    private static string? FindTool(string name, string? knownFolder = null)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Prepend(knownFolder ?? "");
        return folders.Select(folder => folder.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
    }

    private static async Task<string> RunToolAsync(string tool, string[] arguments, CancellationToken token)
    {
        var result = await VisionMediaDecoder.RunAsync(tool, arguments, 512_000, token, TimeSpan.FromMinutes(12))
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = result.Error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault();
            throw new InvalidDataException($"{Path.GetFileNameWithoutExtension(tool)} could not convert this file. {detail}".TrimEnd());
        }
        return Encoding.UTF8.GetString(result.Output);
    }

    private static void RemoveScratch(DirectoryInfo directory)
    {
        try { if (Directory.Exists(directory.FullName)) directory.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^Pages:\s*(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex Pages();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
}

