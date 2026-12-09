using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

public sealed record McpDiscoveryEntry(string Name, string Description, string Setup, Uri ProjectPage,
    string? LocalAddress = null, string? Category = null, int? Stars = null)
{
    public string Details => Stars is { } stars ? $"{Setup} · {stars:N0} GitHub stars" :
        Category is { } category ? $"{Category} · {Setup}" : Setup;
}
public sealed record McpDiscoveryPage(McpDiscoveryEntry[] Entries, string? NextCursor);

public sealed class McpDiscoveryCatalog(HttpClient http)
{
    private static readonly HttpClient Client = new(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    private static readonly McpDiscoveryEntry MarkItDown = new("MarkItDown",
        "Turn PDFs, Word documents, and spreadsheets into text the assistant can read.",
        "Local · Requires Python and the MarkItDown server",
        new("https://github.com/microsoft/markitdown/blob/main/packages/markitdown-mcp/README.md"),
        "http://127.0.0.1:3001/mcp", "Files and documents");

    private static readonly McpDiscoveryEntry Playwright = new("Playwright",
        "Open pages, click controls, and test websites in a browser.",
        "Local · Requires Node.js and the Playwright server",
        new("https://github.com/microsoft/playwright-mcp"), "http://127.0.0.1:8931/mcp", "Browser and web");

    private static readonly Lazy<PickSnapshot> Snapshot = new(LoadSnapshot);
    private static readonly McpDiscoveryEntry[] PracticalPicks =
    [
        MarkItDown,
        Playwright,
        new("Filesystem", "Find and read files in selected folders.",
            "Local reference plugin · Requires a compatible Windows bundle or adapter",
            new("https://github.com/modelcontextprotocol/servers/tree/main/src/filesystem")),
        new("Git", "Inspect repository changes, history, and branches.",
            "Local reference plugin · Requires a compatible Windows bundle or adapter",
            new("https://github.com/modelcontextprotocol/servers/tree/main/src/git")),
        new("Fetch", "Read a public web page and turn it into text for the assistant.",
            "Local reference plugin · Requires a compatible Windows bundle or adapter",
            new("https://github.com/modelcontextprotocol/servers/tree/main/src/fetch"))
    ];

    // Snapshot of widely starred projects, with setup requirements visible before opening a project.
    private static readonly McpDiscoveryEntry[] PopularPicks =
    [
        MarkItDown with { Stars = 200234 },
        Playwright with { Stars = 40679 },
        new("Blender MCP", "Create and edit 3D scenes in Blender.",
            "Local · Requires the Blender add-on and a compatible adapter",
            new("https://github.com/ahujasid/mcp-for-blender"), Stars: 37738),
        new("GitHub MCP Server", "Work with GitHub issues, pull requests, and repositories.",
            "GitHub account · Requires a compatible adapter",
            new("https://github.com/github/github-mcp-server"), Stars: 35051)
    ];

    public McpDiscoveryCatalog() : this(Client) { }

    public static McpDiscoveryEntry[] FindPicks(string query, bool popular)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var picks = popular ? PopularPicks.Concat(Snapshot.Value.Popular).OrderByDescending(entry => entry.Stars)
            : PracticalPicks.Concat(Snapshot.Value.Practical);
        return picks.Where(entry => terms.All(term =>
            entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Category?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
    }

    private static PickSnapshot LoadSnapshot()
    {
        using var data = typeof(McpDiscoveryCatalog).Assembly
            .GetManifestResourceStream("Arcanum.LocalServices.PluginDiscoveryPicks.json")
            ?? throw new InvalidOperationException("The bundled plugin catalog is missing.");
        return JsonSerializer.Deserialize<PickSnapshot>(data)
            ?? throw new InvalidDataException("The bundled plugin catalog is invalid.");
    }

    private sealed record PickSnapshot(McpDiscoveryEntry[] Practical, McpDiscoveryEntry[] Popular);

    public async Task<McpDiscoveryPage> SearchAsync(string query, bool includeHosted, string? cursor,
        CancellationToken cancellationToken = default)
    {
        if (query.Length > 128 || cursor?.Length > 2048)
            throw new ArgumentException("The plugin search is too long.");
        var url = "https://registry.modelcontextprotocol.io/v0.1/servers?version=latest&limit=50" +
            (query.Length == 0 ? "" : "&search=" + Uri.EscapeDataString(query)) +
            (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
        using var response = await http.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        var root = json.RootElement;
        var entries = Items(root, "servers").Select(item => ReadEntry(item, includeHosted)).OfType<McpDiscoveryEntry>().ToArray();
        var next = Read(Property(root, "metadata"), "nextCursor");
        return new(entries, next is { Length: > 0 and <= 2048 } && next != cursor ? next : null);
    }

    private static McpDiscoveryEntry? ReadEntry(JsonElement item, bool includeHosted)
    {
        var status = Read(Property(Property(item, "_meta"), "io.modelcontextprotocol.registry/official"), "status");
        if (status != "active")
            return null;
        var server = Property(item, "server");
        var name = Read(server, "title") ?? Read(server, "name");
        var description = Read(server, "description") ?? "";
        if (string.IsNullOrWhiteSpace(name) || ExplicitlyPaid(description))
            return null;

        var packages = Items(server, "packages").ToArray();
        var bundle = packages.Any(package => Read(package, "registryType") == "mcpb");
        var localPackage = packages.Any(package => Read(Property(package, "transport"), "type") == "stdio");
        if (!bundle && !localPackage && !includeHosted)
            return null;

        var link = WebLink(Read(Property(server, "repository"), "url")) ?? WebLink(Read(server, "websiteUrl"));
        if (link is null)
            return null;
        var setup = bundle ? "MCP bundle available · Check Windows compatibility" :
            localPackage ? "Local package · Review setup steps" : "Hosted service · Check account and plan requirements";
        return new(name[..Math.Min(name.Length, 192)], description[..Math.Min(description.Length, 600)], setup, link);
    }

    internal static bool ExplicitlyPaid(string description)
    {
        var text = description.ToLowerInvariant();
        // A free tier or a statement that explicitly waives payment overrides generic paid-plan wording.
        if (Regex.IsMatch(text, @"\b(?:free tier|free plan|no paid (?:plan|subscription|api key)|no subscription)\b",
                RegexOptions.CultureInvariant))
            return false;
        return Regex.IsMatch(text,
            @"\b(?:paid[- ]only|subscription[- ]only|trial[- ]only|free trial only|only (?:a )?free trial|requires? (?:an? )?(?:paid (?:plan|account|subscription|api key)|active subscription)|(?:paid (?:plan|account|subscription|api key)|subscription) (?:is )?required)\b",
            RegexOptions.CultureInvariant);
    }

    private static Uri? WebLink(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 ? uri : null;

    private static JsonElement Property(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var child) ? child : default;

    private static string? Read(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
