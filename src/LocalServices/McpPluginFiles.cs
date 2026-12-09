using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Arcanum.LocalServices;

internal sealed record McpLaunch(string Name, string DisplayName, string Version, string Executable, string[] Arguments,
    bool IsBundle,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? LoopbackEndpoint = null);
internal sealed record McpRevision(string Digest, McpLaunch Launch);

internal static class McpPluginFiles
{
    internal const string BundleDirectory = "${__dirname}";
    internal const int FileLimit = 2048;
    internal const int CatalogFileLimit = 8192;
    private const long ByteLimit = 256L * 1024 * 1024;
    private const int ManifestLimit = 256 * 1024;
    private static readonly string[] DeviceNames =
        ["CON", "PRN", "AUX", "NUL", "CLOCK$"];

    internal static McpLaunch ExtractBundle(string package, string destination)
    {
        if (!string.Equals(Path.GetExtension(package), ".mcpb", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a local .mcpb bundle.");
        using var source = OpenSource(package);
        if (source.Length > ByteLimit)
            throw new InvalidDataException("The MCP bundle is larger than 256 MB.");
        using var zip = new ZipArchive(source, ZipArchiveMode.Read);
        if (zip.Entries.Count is 0 or > FileLimit)
            throw new InvalidDataException("The MCP bundle has an invalid number of entries.");
        long remaining = ByteLimit;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var relative = RelativePath(directory ? entry.FullName[..^1] : entry.FullName);
            if (!paths.Add(relative) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The MCP bundle contains a duplicate entry or filesystem link.");
            var path = Path.Combine(destination, relative);
            if (directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }
            if (entry.Length > remaining)
                throw new InvalidDataException("The expanded MCP bundle is larger than 256 MB.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var embedded = entry.Open();
            var copied = CopyFile(embedded, path, entry.Length);
            if (copied != entry.Length)
                throw new InvalidDataException("An MCP bundle entry has an invalid size.");
            remaining -= copied;
        }
        return ReadManifest(destination);
    }

    internal static McpLaunch CopyManual(string executable, string name, string version, string[] arguments, string destination)
    {
        var launch = new McpLaunch(BoundedText(name, "plugin name", 128), BoundedText(name, "plugin name", 128),
            BoundedText(version, "plugin version", 64), RelativePath(Path.GetFileName(executable)), arguments, false);
        ValidateArguments(arguments);
        using var source = OpenSource(executable);
        CopyFile(source, Path.Combine(destination, launch.Executable), ByteLimit);
        ValidateExecutable(Path.Combine(destination, launch.Executable));
        return launch;
    }

    private static McpLaunch ReadManifest(string destination)
    {
        var path = Path.Combine(destination, "manifest.json");
        if (!File.Exists(path) || new FileInfo(path).Length > ManifestLimit)
            throw new InvalidDataException("The bundle needs a root manifest.json no larger than 256 KB.");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(path),
            new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = manifest.RootElement;
        var manifestVersion = ReadString(root, "manifest_version") ?? ReadString(root, "dxt_version");
        if (manifestVersion is not ("0.1" or "0.2" or "0.3" or "0.4"))
            throw new InvalidDataException("The bundle declares an unsupported MCPB manifest version.");
        var name = BoundedText(ReadString(root, "name"), "name", 128);
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
            throw new InvalidDataException("The MCP bundle name must use letters, digits, dots, underscores, or hyphens.");
        var version = BoundedText(ReadString(root, "version"), "version", 64);
        var displayName = BoundedText(ReadString(root, "display_name") ?? name, "display name", 128);
        var platforms = Property(Property(root, "compatibility"), "platforms");
        if (platforms.ValueKind != JsonValueKind.Undefined &&
            (platforms.ValueKind != JsonValueKind.Array || !platforms.EnumerateArray().Any(
                item => item.ValueKind == JsonValueKind.String && item.GetString() == "win32")))
            throw new InvalidDataException("This MCP bundle does not declare Windows support.");
        if (HasProperties(Property(root, "user_config")))
            throw new InvalidDataException("This MCP bundle requires user configuration. Arcanum supports self-contained Windows binaries.");

        var server = Property(root, "server");
        if (ReadString(server, "type") != "binary")
            throw new InvalidDataException("This MCP bundle must contain a self-contained Windows binary.");
        var config = Property(server, "mcp_config");
        var windows = Property(Property(config, "platform_overrides"), "win32");
        if (HasProperties(Property(config, "env")) || HasProperties(Property(windows, "env")) ||
            Property(config, "url").ValueKind != JsonValueKind.Undefined ||
            Property(windows, "url").ValueKind != JsonValueKind.Undefined)
            throw new InvalidDataException("Local MCP servers use a fixed environment and standard input/output.");
        var declaredEntry = RelativePath(BoundedText(ReadString(server, "entry_point"), "entry point", 240));
        var command = ReadString(windows, "command") ?? ReadString(config, "command") ?? declaredEntry;
        if (command.StartsWith(BundleDirectory + "/", StringComparison.Ordinal) ||
            command.StartsWith(BundleDirectory + "\\", StringComparison.Ordinal))
            command = command[(BundleDirectory.Length + 1)..];
        var executable = RelativePath(command);
        var args = Property(windows, "args");
        if (args.ValueKind == JsonValueKind.Undefined)
            args = Property(config, "args");
        var arguments = ReadArguments(args);
        ValidateExecutable(Path.Combine(destination, executable));
        return new(name, displayName, version, executable, arguments, true);
    }

    private static bool HasProperties(JsonElement value) =>
        value.ValueKind != JsonValueKind.Undefined && (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any());

    private static JsonElement Property(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string? ReadString(JsonElement obj, string name)
    {
        var value = Property(obj, name);
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Undefined => null,
            _ => throw new InvalidDataException($"The MCP manifest has an invalid {name}.")
        };
    }

    internal static string[] ReadArguments(JsonElement json)
    {
        if (json.ValueKind == JsonValueKind.Undefined)
            return [];
        if (json.ValueKind != JsonValueKind.Array || json.GetArrayLength() > 32)
            throw new InvalidDataException("Use a JSON array of up to 32 launch argument strings.");
        var arguments = json.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString()! : throw new InvalidDataException("Each launch argument must be a string.")).ToArray();
        ValidateArguments(arguments);
        return arguments;
    }

    private static void ValidateArguments(IReadOnlyList<string> arguments)
    {
        if (arguments.Count > 32 || arguments.Any(arg => arg is null || arg.Length > 2048 || arg.Any(char.IsControl) ||
            arg.Replace(BundleDirectory, "", StringComparison.Ordinal).Contains("${", StringComparison.Ordinal)) ||
            arguments.Sum(arg => arg.Length) > 8192)
            throw new InvalidDataException("The MCP server has unsupported launch arguments or substitutions.");
    }

    internal static string BoundedText(string? value, string field, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl))
            throw new InvalidDataException($"Enter a valid {field} of at most {maxLength} characters.");
        return value.Trim();
    }

    internal static string RelativePath(string path)
    {
        var parts = path.Split(['/', '\\']);
        if (path.Length > 240 || parts.Any(UnsafePathComponent))
            throw new InvalidDataException("The MCP plugin contains an unsafe relative path.");
        return Path.Combine(parts);
    }

    private static bool UnsafePathComponent(string name)
    {
        if (name.Length == 0 || name.EndsWith(' ') || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return true;
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return DeviceNames.Contains(stem) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(stem[3]));
    }

    internal static void ValidateExecutable(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidDataException("The MCP server entry point must be a bundled Windows .exe file.");
        using var stream = OpenSource(path);
        using var image = new PEReader(stream);
        var headers = image.PEHeaders;
        if (headers.PEHeader is null || headers.IsDll || !headers.IsExe ||
            headers.CoffHeader.Machine is not (Machine.Amd64 or Machine.I386 or Machine.Arm64) ||
            headers.PEHeader.Subsystem != Subsystem.WindowsCui)
            throw new InvalidDataException("The MCP server must be a Windows console executable.");
    }

    internal static string ComputeDigest(string directory, McpLaunch launch, int fileLimit = FileLimit)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, JsonSerializer.SerializeToUtf8Bytes(launch));
        long remaining = ByteLimit;
        var count = 0;
        var buffer = new byte[64 * 1024];
        foreach (var item in LocalFiles(directory, fileLimit).OrderBy(item => item, StringComparer.Ordinal))
        {
            if (++count > fileLimit)
                throw new InvalidDataException("The MCP plugin exceeds its file limit.");
            Append(hash, JsonSerializer.SerializeToUtf8Bytes(item));
            using var source = OpenSource(Path.Combine(directory, item));
            var size = source.Length;
            if (size > remaining)
                throw new InvalidDataException("The MCP plugin exceeds its expanded size limit.");
            hash.AppendData(BitConverter.GetBytes(size));
            int read;
            while ((read = source.Read(buffer)) != 0)
                hash.AppendData(buffer.AsSpan(0, read));
            remaining -= size;
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void Append(IncrementalHash hash, byte[] bytes)
    {
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }

    internal static void CopySnapshot(string directory, string destination, CancellationToken cancellationToken,
        int fileLimit = FileLimit)
    {
        long remaining = ByteLimit;
        var count = 0;
        foreach (var item in LocalFiles(directory, fileLimit))
        {
            if (++count > fileLimit)
                throw new InvalidDataException("The MCP plugin exceeds its file limit.");
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(destination, item);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = OpenSource(Path.Combine(directory, item));
            remaining -= CopyFile(source, path, remaining);
        }
    }

    private static IEnumerable<string> LocalFiles(string root, int fileLimit)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        while (pending.TryPop(out var directory))
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The MCP plugin contains a filesystem link.");
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > fileLimit * 2)
                    throw new InvalidDataException("The MCP plugin exceeds its filesystem entry limit.");
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("The MCP plugin contains a filesystem link.");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(item);
                else
                    yield return RelativePath(Path.GetRelativePath(root, item));
            }
        }
    }

    private static FileStream OpenSource(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Select a regular local file.");
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    internal static long CopyFile(Stream input, string path, long maximum)
    {
        using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[64 * 1024];
        long copied = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            copied += read;
            if (copied > maximum)
                throw new InvalidDataException("The MCP plugin exceeded its permitted file size.");
            output.Write(buffer, 0, read);
        }
        return copied;
    }
}
