using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

internal static class BundledTextTools
{
    internal const string Id = "builtin-text-tools";
    private const string Version = "1.0.0";
    private const string CountTool = "count_text";
    internal static readonly McpRevision Revision = new(
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Id}@{Version}"))),
        new McpLaunch(Id, "Text Tools", Version, "Arcanum", [], false));

    internal static IReadOnlyList<McpTool> Tools { get; } =
    [
        new(CountTool, "Count words, lines, and Unicode characters in supplied text.",
            JsonSerializer.Deserialize<JsonElement>("""
                {"type":"object","properties":{"text":{"type":"string"}},"required":["text"],"additionalProperties":false}
                """))
    ];

    internal static McpToolResult Call(string name, JsonElement arguments)
    {
        if (name != CountTool)
            throw new InvalidOperationException("Text Tools does not offer that tool.");
        if (!arguments.TryGetProperty("text", out var field) || field.ValueKind != JsonValueKind.String ||
            arguments.EnumerateObject().Count() != 1)
            throw new InvalidDataException("Provide a single text argument.");

        var text = field.GetString()!;
        var characters = 0;
        foreach (var rune in text.EnumerateRunes())
            characters++;
        var lines = text.Length == 0 ? 0 : text.ReplaceLineEndings("\n").Count(character => character == '\n') + 1;
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return new McpToolResult(JsonSerializer.SerializeToElement(new
        {
            content = new[] { new { type = "text", text = $"Words: {words}, lines: {lines}, characters: {characters}" } },
            structuredContent = new { words, lines, characters }
        }), false);
    }
}
