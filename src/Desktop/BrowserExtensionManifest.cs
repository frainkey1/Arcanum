using System.IO;
using System.Text.Json;

namespace Arcanum.Desktop;

internal sealed record BrowserExtensionManifest(string Name, bool HasToolbarAction, string AccessSummary, Version Version,
    IReadOnlySet<string> Capabilities)
{
    private static readonly string[] PermissionFields = ["permissions", "optional_permissions", "host_permissions", "optional_host_permissions"];

    internal bool ExpandsAccess(BrowserExtensionManifest previous) => !Capabilities.IsSubsetOf(previous.Capabilities);

    internal static BrowserExtensionManifest Read(string folder)
    {
        var path = Path.Combine(folder, "manifest.json");
        if (!File.Exists(path))
            throw new InvalidDataException("Choose the folder that contains manifest.json.");
        if (new FileInfo(path).Length > 1024 * 1024)
            throw new InvalidDataException("The extension manifest is too large.");

        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var manifest = document.RootElement;
            if (manifest.ValueKind != JsonValueKind.Object ||
                !manifest.TryGetProperty("manifest_version", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 3 ||
                !manifest.TryGetProperty("name", out var nameValue) || nameValue.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(nameValue.GetString()))
                throw new InvalidDataException("Choose an extension with a valid Manifest V3 manifest.");

            if (manifest.TryGetProperty("theme", out _) ||
                manifest.TryGetProperty("chrome_url_overrides", out _) ||
                manifest.TryGetProperty("chrome_settings_overrides", out _) ||
                manifest.TryGetProperty("side_panel", out _))
                throw new InvalidDataException("This extension depends on browser layout or browser-wide settings.");

            var name = nameValue.GetString()!;
            if (name.Length > 8 && name.StartsWith("__MSG_", StringComparison.Ordinal) && name.EndsWith("__", StringComparison.Ordinal))
                name = ReadLocalizedName(folder, manifest, name);
            var access = RequestedAccess(manifest);
            var packageVersion = manifest.TryGetProperty("version", out var packageVersionValue) &&
                packageVersionValue.ValueKind == JsonValueKind.String ? packageVersionValue.GetString() : null;
            return new(name, manifest.TryGetProperty("action", out _), access, ChromeWebStore.ParseExtensionVersion(packageVersion),
                ReadCapabilities(manifest));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The extension manifest is not valid JSON.", error);
        }
    }

    private static string ReadLocalizedName(string folder, JsonElement manifest, string key)
    {
        if (manifest.TryGetProperty("default_locale", out var localeValue) && localeValue.ValueKind == JsonValueKind.String &&
            localeValue.GetString() is { Length: > 0 and <= 24 } locale && locale.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            var path = Path.Combine(folder, "_locales", locale, "messages.json");
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length <= 1024 * 1024)
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty(key[6..^2], out var entry) && entry.ValueKind == JsonValueKind.Object &&
                        entry.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                        message.GetString() is { Length: > 0 } text)
                        return text;
                }
            }
            catch (JsonException) { }
        }
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
    }

    private static string RequestedAccess(JsonElement manifest)
    {
        var requested = PermissionFields.SelectMany(field => ReadStrings(manifest, field));
        if (manifest.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
            requested = requested.Concat(scripts.EnumerateArray().SelectMany(script => ReadStrings(script, "matches")));
        var entries = requested.Distinct(StringComparer.Ordinal).Take(9).ToArray();
        var lines = entries.Take(8).Select(value => "• " + value[..Math.Min(value.Length, 140)]);
        if (entries.Length > 8)
            lines = lines.Append("• Additional entries in the extension manifest");
        return string.Join("\n", lines);
    }

    private static HashSet<string> ReadCapabilities(JsonElement manifest)
    {
        var capabilities = PermissionFields.SelectMany(field => ReadStrings(manifest, field).Select(value => $"{field}:{value}"))
            .ToHashSet(StringComparer.Ordinal);
        if (manifest.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
            foreach (var script in scripts.EnumerateArray().Where(script => script.ValueKind == JsonValueKind.Object))
            {
                var scope = string.Join("|", script.EnumerateObject()
                    .Where(property => property.Name is not ("matches" or "js" or "css" or "run_at"))
                    .OrderBy(property => property.Name, StringComparer.Ordinal)
                    .Select(property => $"{property.Name}={property.Value.GetRawText()}"));
                foreach (var match in ReadStrings(script, "matches"))
                    capabilities.Add($"content:{match}|{scope}");
            }
        if (manifest.TryGetProperty("externally_connectable", out var external))
            capabilities.Add($"external:{external.GetRawText()}");
        return capabilities;
    }

    private static IEnumerable<string> ReadStrings(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var values) &&
        values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)
            : [];
}
