using System.Buffers;
using System.ComponentModel;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Arcanum.LocalServices;

public sealed partial class SkillLibrary
{
    private static readonly char[] UnsafePortableCharacters = ['<', '>', ':', '"', '|', '?', '*'];

    private void InstallStarters()
    {
        var marker = Path.Combine(root, ".starters-installed");
        if (File.Exists(marker))
            return;
        Seed("document-review", """
            ---
            name: Document review
            description: Review a document for its audience, purpose, clarity, and accuracy.
            metadata:
              version: 1.0.0
            ---

            Use the attached document or the text the user provides. Identify its purpose and audience from the request and document. Ask for missing context only when it would change the review. Start with the highest-impact findings. Cite a heading, page, or brief excerpt for each finding when available. Preserve wording that already works. Make concrete suggestions, and distinguish accuracy concerns from editorial preferences.
            """);
        Seed("research", """
            ---
            name: Research
            description: Investigate a question and connect findings to the available sources.
            metadata:
              version: 1.0.0
            ---

            Use the question and supplied sources to establish scope. Check dates, source quality, and what each source actually supports. Use authorized research tools when available. Cite the sources used for material claims. Identify disagreements and gaps in the evidence. Report the findings in an order that helps the user act or decide.
            """);
        AtomicWrite(marker, temp => File.WriteAllText(temp, ""));
    }

    private void InstallBundledSkills()
    {
        var marker = Path.Combine(root, ".bundled-skills-v1-installed");
        if (File.Exists(marker))
            return;

        const string prefix = "Arcanum.BundledSkills.";
        const string suffix = ".md";
        var assembly = typeof(SkillLibrary).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal))
                continue;
            var id = name[prefix.Length..^suffix.Length];
            if (Path.Exists(SkillPath(id)))
                continue;
            using var resource = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(resource, Utf8);
            Seed(id, reader.ReadToEnd());
        }

        AtomicWrite(marker, temp => File.WriteAllText(temp, ""));
    }

    private void Seed(string id, string markdown)
    {
        if (!Path.Exists(SkillPath(id)))
            AddPackage(id, folder => File.WriteAllText(Path.Combine(folder, MarkdownFile), markdown, Utf8), enabled: true);
    }

    private static IEnumerable<(string Path, string RelativePath)> EnumerateBundle(string rootFolder)
    {
        var pending = new Queue<string>();
        pending.Enqueue(rootFolder);
        var scanned = 0;
        while (pending.TryDequeue(out var folder))
        {
            EnsurePlainDirectory(folder);
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                if (++scanned >= MaximumEntries)
                    throw new InvalidDataException("The skill contains too many files or folders.");
                var isRootEntry = folder == rootFolder;
                if (isRootEntry && (item.Name.StartsWith('.') || item.Name.Equals(MarkdownFile, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var relative = Path.GetRelativePath(rootFolder, item.FullName);
                if (item is DirectoryInfo && isRootEntry && !BundleFolders.Contains(item.Name))
                    continue;
                _ = PortableParts(relative);
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"The skill bundle contains a linked path: {relative}");
                if (item is DirectoryInfo)
                    pending.Enqueue(item.FullName);
                else
                    yield return (item.FullName, relative);
            }
        }
    }

    private static List<(ZipArchiveEntry Entry, string RelativePath)> ReadArchiveEntries(ZipArchive archive)
    {
        if (archive.Entries.Count > MaximumEntries)
            throw new InvalidDataException("The skill archive contains too many entries.");

        var normalized = new List<(ZipArchiveEntry Entry, string[] Parts, bool Directory)>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            var portable = entry.FullName.Replace('\\', '/');
            var directory = portable.EndsWith('/');
            var parts = PortableParts(directory ? portable[..^1] : portable);
            var type = (entry.ExternalAttributes >> 16) & 0xF000;
            if (type is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The skill archive contains a linked or unsupported entry.");
            if (!paths.Add(string.Join('/', parts)))
                throw new InvalidDataException("The skill archive contains duplicate paths.");
            normalized.Add((entry, parts, directory));
        }
        var markdown = normalized.Where(item => !item.Directory && item.Parts.Length <= 2 &&
            item.Parts[^1].Equals(MarkdownFile, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (markdown.Length != 1)
            throw new InvalidDataException("The archive must contain one skill folder with a SKILL.md file.");

        var prefixLength = markdown[0].Parts.Length - 1;
        var total = 0L;
        var files = new List<(ZipArchiveEntry, string)>();
        foreach (var item in normalized)
        {
            if (prefixLength == 1 && !item.Parts[0].Equals(markdown[0].Parts[0], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive files must belong to the same skill folder.");
            if (item.Directory)
                continue;
            var parts = item.Parts[prefixLength..];
            if (parts.Length == 0 || (parts.Length > 1 && !BundleFolders.Contains(parts[0])))
                throw new InvalidDataException("Use the references, scripts, or assets folders for bundled files.");
            var relative = item.Entry == markdown[0].Entry ? MarkdownFile : string.Join('/', parts);
            if (item.Entry.Length > MaximumFileBytes || (total += item.Entry.Length) > MaximumPackageBytes)
                throw new InvalidDataException("The skill archive exceeds its file or total size limit.");
            files.Add((item.Entry, relative));
        }
        return files;
    }

    private static string[] PortableParts(string path)
    {
        var parts = path.Split(['/', '\\']);
        if (path.Length > 240 || parts.Length > 16 || parts.Any(part =>
            part.Length is 0 or > 100 || part.StartsWith('.') || part.EndsWith('.') ||
            part.AsSpan().Trim().Length != part.Length || part.IndexOfAny(UnsafePortableCharacters) >= 0 ||
            part.Any(char.IsControl) || IsDeviceName(part)))
            throw new InvalidDataException($"The skill contains an invalid relative path: {path}");
        return parts;
    }

    private static bool IsDeviceName(string part)
    {
        var name = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) &&
             "0123456789¹²³".Contains(name[^1]));
    }

    private static void EnsurePlainDirectory(string folder)
    {
        var attributes = File.GetAttributes(folder);
        if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"Select a regular skill folder: {Path.GetFileName(folder)}");
    }

    private static FileStream OpenPlainFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException($"The skill file must be a regular file: {Path.GetFileName(path)}");

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!GetFileInformationByHandle(stream.SafeFileHandle, out var information))
                    throw new IOException("Could not verify a skill file.", new Win32Exception());
                if (information.NumberOfLinks != 1)
                    throw new InvalidDataException($"The skill file has multiple filesystem links: {Path.GetFileName(path)}");
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string ReadText(string path, int limit)
    {
        using var stream = OpenPlainFile(path);
        return ReadText(stream, limit);
    }

    private static string ReadText(Stream stream, int limit)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(limit + 1);
        try
        {
            var length = stream.ReadAtLeast(bytes.AsSpan(0, limit + 1), limit + 1, throwOnEndOfStream: false);
            if (length > limit)
                throw new InvalidDataException("The text file exceeds the 128 KiB size limit.");
            using var reader = new StreamReader(new MemoryStream(bytes, 0, length), Utf8, detectEncodingFromByteOrderMarks: true);
            var value = reader.ReadToEnd();
            if (value.Contains('\0'))
                throw new InvalidDataException("The bundled file is binary.");
            return value;
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("The bundled file is not supported text.", error);
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private static void CopyFile(string source, string destination, ref int remaining)
    {
        using var stream = OpenPlainFile(source);
        CopyFile(stream, destination, stream.Length, ref remaining);
    }

    private static void CopyFile(Stream source, string destination, long expectedLength, ref int remaining)
    {
        if (expectedLength > MaximumFileBytes || expectedLength > remaining)
            throw new InvalidDataException("The skill bundle exceeds its file or total size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        Span<byte> buffer = stackalloc byte[8192];
        var left = expectedLength;
        while (left > 0)
        {
            var count = source.Read(buffer[..(int)Math.Min(buffer.Length, left)]);
            if (count == 0)
                throw new InvalidDataException("A skill file ended before its declared size.");
            left -= count;
            target.Write(buffer[..count]);
        }
        if (source.ReadByte() != -1)
            throw new InvalidDataException("A skill file grew beyond its declared size.");
        remaining -= (int)expectedLength;
    }

    private static void AtomicWrite(string file, Action<string> write)
    {
        var temp = TempPath(Path.GetDirectoryName(file)!);
        try
        {
            write(temp);
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static string TempPath(string folder) => Path.Combine(folder, $".skill-{Guid.NewGuid():N}");

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
