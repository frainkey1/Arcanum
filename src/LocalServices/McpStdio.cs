using System.Text.Json;

namespace Arcanum.LocalServices;

public sealed record McpTool(string Name, string Description, JsonElement InputSchema);
public sealed record McpToolResult(JsonElement Result, bool IsError);

internal sealed class McpStdio(Stream? input, Stream? output, McpLoopbackHttp? http = null)
{
    private const string PreferredVersion = "2025-11-25";
    private const int MaximumFrameBytes = 256 * 1024;
    private const int MaximumTools = 256;
    private const int MaximumOutputBytes = 2 * 1024 * 1024;
    private static readonly JsonDocumentOptions JsonLimits = new() { MaxDepth = 32, AllowDuplicateProperties = false };
    private Stream? reader = output is null ? null : new BufferedStream(output);
    private readonly byte[] frame = new byte[MaximumFrameBytes];
    private int nextId;
    private int outputBytes;

    public bool Initialize()
    {
        var result = Request("initialize", new
        {
            protocolVersion = PreferredVersion,
            capabilities = new { },
            clientInfo = new { name = "Arcanum", version = "1.0" }
        });
        if (!result.TryGetProperty("protocolVersion", out var version) || version.ValueKind != JsonValueKind.String ||
            version.GetString() is not (PreferredVersion or "2025-06-18" or "2025-03-26" or "2024-11-05"))
            throw new InvalidDataException("The MCP server returned an unsupported protocol version.");
        if (!result.TryGetProperty("capabilities", out var capabilities) || capabilities.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The MCP server returned invalid capabilities.");
        if (http is not null)
            http.ProtocolVersion = version.GetString();
        Write(new { jsonrpc = "2.0", method = "notifications/initialized" });
        return capabilities.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Object;
    }

    public IReadOnlyList<McpTool> ListTools()
    {
        var tools = new List<McpTool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < 16; page++)
        {
            var result = Request("tools/list", cursor is null ? new { } : new { cursor });
            if (!result.TryGetProperty("tools", out var entries) || entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The MCP server returned an invalid tool list.");
            foreach (var entry in entries.EnumerateArray())
            {
                if (tools.Count >= MaximumTools || entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    name.GetString() is not { Length: > 0 and <= 128 } toolName ||
                    !toolName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') || !names.Add(toolName) ||
                    !entry.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("The MCP server returned invalid, repeated, or too many tools.");
                var description = entry.TryGetProperty("description", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString() ?? "" : "";
                tools.Add(new(toolName, description[..Math.Min(description.Length, 4096)], schema.Clone()));
            }
            if (!result.TryGetProperty("nextCursor", out var next))
                return tools;
            if (next.ValueKind != JsonValueKind.String || next.GetString() is not { Length: > 0 and <= 1024 } token ||
                !cursors.Add(token))
                throw new InvalidDataException("The MCP server returned an invalid tool-list cursor.");
            cursor = token;
        }
        throw new InvalidDataException("The MCP server exceeded the tool-list page limit.");
    }

    public McpToolResult CallTool(string name, JsonElement arguments)
    {
        var result = Request("tools/call", new { name, arguments });
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The MCP server returned an invalid tool result.");
        var isError = result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True;
        return new(result, isError);
    }

    private JsonElement Request(string method, object parameters)
    {
        var id = ++nextId;
        Write(new { jsonrpc = "2.0", id, method, @params = parameters }, expectsReply: true);
        for (var messageNumber = 0; messageNumber < 32; messageNumber++)
        {
            using var message = Read();
            var root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("jsonrpc", out var rpc) ||
                rpc.ValueKind != JsonValueKind.String || rpc.GetString() != "2.0")
                throw new InvalidDataException("The MCP server sent invalid JSON-RPC.");
            if (root.TryGetProperty("method", out var incoming) && incoming.ValueKind == JsonValueKind.String &&
                !root.TryGetProperty("id", out _))
                continue;
            if (!root.TryGetProperty("id", out var receivedId) || receivedId.ValueKind != JsonValueKind.Number ||
                !receivedId.TryGetInt32(out var responseId) || responseId != id)
                throw new InvalidDataException("The MCP server sent an unexpected response.");
            if (root.TryGetProperty("error", out _))
                throw new InvalidDataException($"The MCP server reported a JSON-RPC error for {method}.");
            if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
                return result.Clone();
            throw new InvalidDataException("The MCP server returned an invalid JSON-RPC result.");
        }
        throw new InvalidDataException("The MCP server exceeded the notification limit.");
    }

    private JsonDocument Read()
    {
        for (var size = 0; size < frame.Length; size++)
        {
            if (++outputBytes > MaximumOutputBytes)
                throw new InvalidDataException("The MCP server exceeded the session output limit.");
            var value = reader?.ReadByte() ?? -1;
            if (value == -1)
                throw new EndOfStreamException("The MCP server closed its output before replying.");
            if (value == '\n')
                return JsonDocument.Parse(frame.AsMemory(0, size), JsonLimits);
            frame[size] = (byte)value;
        }
        throw new InvalidDataException("The MCP server exceeded the message size limit.");
    }

    private void Write<T>(T message, bool expectsReply = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        if (bytes.Length >= MaximumFrameBytes)
            throw new InvalidDataException("The MCP request exceeded the message size limit.");
        if (http is not null)
        {
            reader?.Dispose();
            reader = http.Exchange(bytes, expectsReply);
            return;
        }
        input!.Write(bytes);
        input.WriteByte((byte)'\n');
        input.Flush();
    }
}
