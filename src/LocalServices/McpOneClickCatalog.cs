using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed record McpOneClickEntry(string Id, string Name, string Description, string Category,
    string? Version = null, Uri? Url = null, string? Sha256 = null, Uri? ProjectPage = null,
    McpCatalogRecipe? Recipe = null);

public sealed record McpCatalogArtifact(Uri Url, string Sha256, string? Target = null);
public sealed record McpCatalogRecipe(string Kind, string Entrypoint, string? Requirement = null,
    McpCatalogArtifact? Runtime = null, McpCatalogArtifact[]? Packages = null, bool RequiresX64V3 = false,
    string? NodeExport = null);

public static class McpOneClickCatalog
{
    private static readonly Lazy<McpOneClickEntry[]> Entries = new(Load);

    public static McpOneClickEntry[] Find(string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return Entries.Value.Where(entry => terms.All(term =>
            entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Category.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    public static bool CanInstall(McpOneClickEntry entry) => McpDistributionInstaller.CanInstall(entry);

    internal static McpOneClickEntry? FindById(string id) => Entries.Value.FirstOrDefault(
        entry => entry.Id.Equals(id, StringComparison.Ordinal));

    internal static McpOneClickEntry Get(string id) => FindById(id)
        ?? throw new InvalidOperationException("This plugin is unavailable in the one-click catalog.");

    private static McpOneClickEntry[] Load()
    {
        using var source = typeof(McpOneClickCatalog).Assembly
            .GetManifestResourceStream("Arcanum.LocalServices.OneClickPlugins.json")
            ?? throw new InvalidOperationException("The one-click plugin catalog is missing.");
        var downloads = JsonSerializer.Deserialize<McpOneClickEntry[]>(source)
            ?? throw new InvalidDataException("The one-click plugin catalog is invalid.");
        return [new(BundledTextTools.Id, "Text Tools", "Count words, lines, and characters in text.", "Practical"), .. downloads];
    }
}
