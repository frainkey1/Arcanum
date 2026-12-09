using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Arcanum.LocalServices;

internal sealed class McpLoopbackHttp(Uri endpoint, CancellationToken cancellationToken)
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false
    });
    private string? sessionId;
    public string? ProtocolVersion { get; set; }

    internal static Uri ParseEndpoint(string address)
    {
        if (address.Length > 1024 || !Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp || uri.Host is not ("127.0.0.1" or "[::1]") ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Enter the HTTP MCP address on 127.0.0.1 or [::1], including its port and path.");
        return uri;
    }

    public Stream? Exchange(byte[] bytes, bool expectsReply) =>
        ExchangeAsync(bytes, expectsReply).GetAwaiter().GetResult();

    private async Task<Stream?> ExchangeAsync(byte[] bytes, bool expectsReply)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(bytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (sessionId is not null)
            request.Headers.Add("Mcp-Session-Id", sessionId);
        if (ProtocolVersion is not null)
            request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        using var reply = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!reply.IsSuccessStatusCode)
            throw new InvalidDataException($"The local MCP server returned HTTP {(int)reply.StatusCode}. Check its address and tray app.");
        if (!expectsReply)
            return null;
        if (reply.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
        {
            var value = sessions.FirstOrDefault();
            if (value is not { Length: > 0 and <= 256 } || value.Any(c => c is < '!' or > '~'))
                throw new InvalidDataException("The local MCP server returned an invalid session ID.");
            sessionId = value;
        }

        await using var input = await reply.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var type = reply.Content.Headers.ContentType?.MediaType;
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (count == 0)
                break;
            if (buffer.Length + count > 2 * 1024 * 1024)
                throw new InvalidDataException("The local MCP response exceeds the size limit.");
            buffer.Write(chunk, 0, count);
        }
        if (type == "application/json")
        {
            using var document = JsonDocument.Parse(buffer.ToArray());
            return new MemoryStream(Encoding.UTF8.GetBytes(document.RootElement.GetRawText()
                .Replace("\r", "").Replace("\n", "") + "\n"));
        }
        if (type != "text/event-stream")
            throw new InvalidDataException("The address did not return an MCP response. Use the server endpoint shown by the tray app.");
        var body = Encoding.UTF8.GetString(buffer.ToArray());
        var frames = new List<string>();
        foreach (var item in body.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var data = item.Split('\n').Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                .Select(line => line[5..].TrimStart(' '));
            var frame = string.Join(" ", data);
            if (!string.IsNullOrWhiteSpace(frame))
                frames.Add(frame);
        }
        return new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", frames) + "\n"));
    }
}
