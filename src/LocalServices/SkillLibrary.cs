using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed record LocalSkill(string Id, string Name, string Description, string Version, bool IsEnabled,
    IReadOnlyList<string> Files);

public sealed partial class SkillLibrary
{
    private const string MarkdownFile = "SKILL.md";
    private const string DisabledFile = ".disabled";
    private const int MaximumMarkdownBytes = 128 * 1024;
    private const int MaximumFileBytes = 8 * 1024 * 1024;
    private const int MaximumPackageBytes = 32 * 1024 * 1024;
    private const int MaximumEntries = 256;
    private const int MaximumReferenceChars = 6_000;
    private const int MaximumChatChars = 24_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> BundleFolders = new(StringComparer.OrdinalIgnoreCase)
        { "references", "scripts", "assets" };
    private static readonly HashSet<string> TextReferenceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".txt", ".csv", ".tsv", ".json", ".yaml", ".yml", ".xml" };
    private readonly string root;
    private readonly object gate = new();

    public SkillLibrary(string rootPath, bool includeStarterSkills = true)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        Directory.CreateDirectory(root);
        EnsurePlainDirectory(root);
        if (includeStarterSkills)
        {
            InstallStarters();
            InstallBundledSkills();
        }
    }

    public event EventHandler? Changed;

    public IReadOnlyList<LocalSkill> GetSkills()
    {
        lock (gate)
        {
            EnsurePlainDirectory(root);
            var skills = new List<LocalSkill>();
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                var id = Path.GetFileName(folder);
                if (!IsId(id))
                    continue;
                try { skills.Add(ReadSkill(id, folder)); }
                catch (Exception error) when (IsPackageError(error)) { }
            }
            return skills.OrderBy(skill => skill.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(skill => skill.Id).ToArray();
        }
    }

    public LocalSkill? ResolveEnabled(string? id)
    {
        if (id is null || !IsId(id))
            return null;
        lock (gate)
        {
            try
            {
                var skill = ReadSkill(id, SkillPath(id));
                return skill.IsEnabled ? skill : null;
            }
            catch (Exception error) when (IsPackageError(error)) { return null; }
        }
    }

    public string GetChatInstructions(LocalSkill skill)
    {
        lock (gate)
        {
            var current = ResolveEnabled(skill.Id);
            if (current is null)
                return "";
            var (_, body) = ParseMarkdown(ReadMarkdown(current.Id));
            var output = new StringBuilder($"Skill: {current.Name} ({current.Version})\n{current.Description}\n\n");
            AppendBounded(output, body.AsSpan());
            foreach (var file in current.Files.Where(IsTextReference))
            {
                if (output.Length >= MaximumChatChars)
                    break;
                try
                {
                    var reference = ReadBundledText(current.Id, file);
                    AppendBounded(output, $"\n\nSkill reference: {file}\n".AsSpan());
                    AppendBounded(output, reference.AsSpan(0, Math.Min(reference.Length, MaximumReferenceChars)));
                }
                catch (Exception error) when (IsPackageError(error)) { }
            }
            return output.ToString();
        }
    }

    public string ReadMarkdown(string id)
    {
        lock (gate)
        {
            var folder = SkillPath(id);
            EnsurePlainDirectory(folder);
            return ReadText(Path.Combine(folder, MarkdownFile), MaximumMarkdownBytes);
        }
    }

    public string ReadBundledText(string id, string relativePath)
    {
        lock (gate)
        {
            var parts = PortableParts(relativePath);
            if (parts[0].Equals(MarkdownFile, StringComparison.OrdinalIgnoreCase) ||
                (parts.Length > 1 && !BundleFolders.Contains(parts[0])))
                throw new InvalidDataException("Select a file from the skill bundle.");
            var folder = SkillPath(id);
            EnsurePlainDirectory(folder);
            foreach (var part in parts[..^1])
            {
                folder = Path.Combine(folder, part);
                EnsurePlainDirectory(folder);
            }
            return ReadText(Path.Combine(folder, parts[^1]), MaximumMarkdownBytes);
        }
    }

    public LocalSkill Save(string? id, string markdown)
    {
        var (metadata, _) = ParseMarkdown(markdown);
        if (Utf8.GetByteCount(markdown) > MaximumMarkdownBytes)
            throw new InvalidDataException("SKILL.md is larger than 128 KiB.");

        LocalSkill result;
        lock (gate)
        {
            if (id is null)
            {
                result = AddPackage(NewId(metadata.Name), folder => File.WriteAllText(Path.Combine(folder, MarkdownFile), markdown, Utf8), enabled: true);
            }
            else
            {
                var folder = SkillPath(id);
                _ = ReadSkill(id, folder);
                var file = Path.Combine(folder, MarkdownFile);
                AtomicWrite(file, temp => File.WriteAllText(temp, markdown, Utf8));
                result = ReadSkill(id, folder);
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public LocalSkill ImportFolder(string sourceFolder)
    {
        sourceFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        EnsurePlainDirectory(sourceFolder);
        var markdown = Path.Combine(sourceFolder, MarkdownFile);
        var (metadata, _) = ParseMarkdown(ReadText(markdown, MaximumMarkdownBytes));
        return Import(metadata.Name, folder =>
        {
            var remaining = MaximumPackageBytes;
            CopyFile(markdown, Path.Combine(folder, MarkdownFile), ref remaining);
            foreach (var item in EnumerateBundle(sourceFolder))
                CopyFile(item.Path, Path.Combine(folder, item.RelativePath), ref remaining);
        });
    }

    public LocalSkill ImportArchive(string path)
    {
        using var source = OpenPlainFile(Path.GetFullPath(path));
        if (source.Length > MaximumPackageBytes + 1024 * 1024)
            throw new InvalidDataException("The skill ZIP is larger than 33 MiB.");
        using var archive = new ZipArchive(source, ZipArchiveMode.Read);
        var entries = ReadArchiveEntries(archive);
        var markdown = entries.Single(item => item.RelativePath == MarkdownFile).Entry;
        string content;
        using (var stream = markdown.Open())
            content = ReadText(stream, MaximumMarkdownBytes);
        var (metadata, _) = ParseMarkdown(content);
        return Import(metadata.Name, folder =>
        {
            var remaining = MaximumPackageBytes;
            foreach (var item in entries)
            {
                using var stream = item.Entry.Open();
                CopyFile(stream, Path.Combine(folder, item.RelativePath), item.Entry.Length, ref remaining);
            }
        });
    }

    public void Export(string id, string archivePath)
    {
        archivePath = Path.GetFullPath(archivePath);
        var relative = Path.GetRelativePath(root, archivePath);
        if (!Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Choose an export location outside the local Skills library.");

        lock (gate)
        {
            var folder = SkillPath(id);
            _ = ReadSkill(id, folder);
            AtomicWrite(archivePath, temp =>
            {
                using var archive = ZipFile.Open(temp, ZipArchiveMode.Create);
                var total = 0L;
                foreach (var item in EnumerateBundle(folder).Prepend((Path.Combine(folder, MarkdownFile), MarkdownFile)))
                {
                    using var source = OpenPlainFile(item.Item1);
                    total += source.Length;
                    if (source.Length > MaximumFileBytes || total > MaximumPackageBytes)
                        throw new InvalidDataException("The skill bundle is too large to export.");
                    var entry = archive.CreateEntry($"{id}/{item.Item2.Replace('\\', '/')}");
                    using var destination = entry.Open();
                    source.CopyTo(destination);
                }
            });
        }
    }

    public void SetEnabled(string id, bool enabled)
    {
        lock (gate)
        {
            var folder = SkillPath(id);
            _ = ReadSkill(id, folder);
            var marker = Path.Combine(folder, DisabledFile);
            if (enabled)
                File.Delete(marker);
            else
                AtomicWrite(marker, temp => File.WriteAllText(temp, ""));
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(string id)
    {
        lock (gate)
        {
            var folder = SkillPath(id);
            EnsurePlainDirectory(folder);
            // Hide the package in one move before cleaning it up, even if cleanup encounters a locked file.
            var retired = TempPath(root);
            Directory.Move(folder, retired);
            Directory.Delete(retired, recursive: true);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private LocalSkill Import(string name, Action<string> populate)
    {
        LocalSkill result;
        lock (gate)
            result = AddPackage(NewId(name), populate, enabled: false);
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private LocalSkill AddPackage(string id, Action<string> populate, bool enabled)
    {
        var destination = SkillPath(id);
        var staging = TempPath(root);
        Directory.CreateDirectory(staging);
        try
        {
            populate(staging);
            if (!enabled)
                File.WriteAllText(Path.Combine(staging, DisabledFile), "");
            var result = ReadSkill(id, staging);
            Directory.Move(staging, destination);
            return result;
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private LocalSkill ReadSkill(string id, string folder)
    {
        EnsurePlainDirectory(folder);
        var (metadata, _) = ParseMarkdown(ReadText(Path.Combine(folder, MarkdownFile), MaximumMarkdownBytes));
        var files = EnumerateBundle(folder).Select(item => item.RelativePath.Replace('\\', '/'))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(id, metadata.Name, metadata.Description, metadata.Version, !File.Exists(Path.Combine(folder, DisabledFile)), files);
    }

    private string SkillPath(string id)
    {
        if (!IsId(id))
            throw new InvalidDataException("The skill identifier is invalid.");
        EnsurePlainDirectory(root);
        return Path.Combine(root, id);
    }

    private string NewId(string name)
    {
        var raw = new string(name.ToLowerInvariant().Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-').ToArray());
        var stem = string.Join('-', raw.Split('-', StringSplitOptions.RemoveEmptyEntries));
        stem = stem.Length switch { 0 => "skill", > 52 => stem[..52].TrimEnd('-'), _ => stem };
        if (!IsId(stem))
            stem = "skill-" + stem;
        var id = stem;
        for (var number = 2; Path.Exists(SkillPath(id)); number++)
            id = $"{stem}-{number.ToString(CultureInfo.InvariantCulture)}";
        return id;
    }

    private static bool IsId(string id) => id.Length is > 0 and <= 64 &&
        id.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-') &&
        id[0] != '-' && id[^1] != '-' && !IsDeviceName(id);

    private static bool IsTextReference(string file) => file.StartsWith("references/", StringComparison.OrdinalIgnoreCase) &&
        TextReferenceExtensions.Contains(Path.GetExtension(file));

    private static void AppendBounded(StringBuilder target, ReadOnlySpan<char> text)
    {
        var length = Math.Min(text.Length, MaximumChatChars - target.Length);
        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
            length--;
        target.Append(text[..length]);
    }

    private static bool IsPackageError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException;

    private static (SkillMetadata Metadata, string Body) ParseMarkdown(string markdown)
    {
        if (markdown.Contains('\0'))
            throw new InvalidDataException("SKILL.md must be a text document.");
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var end = Array.FindIndex(lines, 1, line => line.TrimEnd() == "---");
        if (lines[0].TrimStart('\uFEFF').TrimEnd() != "---" || end < 0)
            throw new InvalidDataException("SKILL.md must start with a metadata block enclosed by --- lines.");

        string name = "", description = "", version = "";
        var nestedMetadata = false;
        for (var index = 1; index < end; index++)
        {
            var line = lines[index];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                continue;
            var topLevel = line.Length == trimmed.Length;
            if (topLevel)
                nestedMetadata = false;
            var separator = trimmed.IndexOf(':');
            if (separator < 0)
                continue;
            var key = trimmed[..separator].TrimEnd();
            var value = trimmed[(separator + 1)..].Trim();
            if (topLevel && key == "metadata")
            {
                nestedMetadata = value.Length == 0;
                continue;
            }
            if (key != "version" && !(topLevel && key is "name" or "description"))
                continue;
            if (!topLevel && !nestedMetadata)
                continue;
            var indent = line.Length - trimmed.Length;
            if (value.Length > 0 && value[0] is '>' or '|')
            {
                var text = new List<string>();
                while (index + 1 < end)
                {
                    var next = lines[index + 1];
                    var content = next.TrimStart();
                    if (content.Length > 0 && next.Length - content.Length <= indent)
                        break;
                    index++;
                    text.Add(content);
                }
                value = string.Join(value[0] == '>' ? ' ' : '\n', text).Trim();
            }
            else
                value = ReadScalar(value);

            switch (key)
            {
                case "name": name = value; break;
                case "description": description = value; break;
                case "version": version = value; break;
            }
        }
        var body = string.Join('\n', lines.Skip(end + 1)).Trim();
        if (name.Length is 0 or > 100 || description.Length is 0 or > 1_024 || version.Length > 64 || body.Length == 0)
            throw new InvalidDataException("Provide a name, a description, and instructions. Keep metadata within 100, 1,024, and 64 characters for name, description, and version.");
        return (new(name, description, version.Length == 0 ? "1.0.0" : version), body);
    }

    private static string ReadScalar(string value)
    {
        if (value.StartsWith('\''))
        {
            var end = value.LastIndexOf('\'');
            if (end > 0)
                return value[1..end].Replace("''", "'", StringComparison.Ordinal).Trim();
        }
        if (value.StartsWith('"'))
        {
            var end = value.LastIndexOf('"');
            if (end > 0)
            {
                try { return (JsonSerializer.Deserialize<string>(value[..(end + 1)]) ?? "").Trim(); }
                catch (JsonException) { return value[1..end].Trim(); }
            }
        }
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        return comment < 0 ? value : value[..comment].TrimEnd();
    }

    private sealed record SkillMetadata(string Name, string Description, string Version);
}
