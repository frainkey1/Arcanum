using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arcanum.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Arcanum.LocalServices;

public sealed record DeveloperApiLogEntry(DateTimeOffset Time, string Route, int StatusCode, int Milliseconds);

public sealed class DeveloperApiHost : IAsyncDisposable
{
    public const int MaxOutputTokens = 512;
    private const int RequestBytes = 32 * 1024;
    private const int ResponseCharacters = 64 * 1024;
    private const int LogLimit = 50;
    private static readonly JsonSerializerOptions RequestJson = new()
    {
        MaxDepth = 8,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly DeveloperApiAccess access;
    private readonly Func<DeveloperApiRequest, CancellationToken, Task<DeveloperApiCompletion>> completeAsync;
    private readonly CancellationTokenSource stopped = new();
    private readonly ConcurrentQueue<DeveloperApiLogEntry> log = new();
    private readonly string probeCredential = DeveloperApiAccess.CreateSecret();
    private readonly IHost host;
    private Dictionary<string, DeveloperApiModel> catalog = new(StringComparer.Ordinal);
    private int generating;
    private int disposed;

    private DeveloperApiHost(int port, IReadOnlyList<DeveloperApiModel> models, DeveloperApiAccess access,
        Func<DeveloperApiRequest, CancellationToken, Task<DeveloperApiCompletion>> completeAsync)
    {
        Port = port;
        this.access = access;
        this.completeAsync = completeAsync;
        UpdateCatalog(models);
        host = new HostBuilder()
            .ConfigureLogging(loggers => loggers.ClearProviders())
            .ConfigureServices(services => services.Configure<HostOptions>(options =>
                options.ShutdownTimeout = TimeSpan.FromSeconds(5)))
            .ConfigureWebHost(
                web => web.UseSetting(WebHostDefaults.PreventHostingStartupKey, "true")
                    .UseKestrelCore()
                    .ConfigureKestrel(options =>
                    {
                        options.Listen(IPAddress.Loopback, Port, listen => listen.Protocols = HttpProtocols.Http1);
                        options.AddServerHeader = false;
                        options.Limits.MaxConcurrentConnections = 8;
                        options.Limits.MaxConcurrentUpgradedConnections = 0;
                        options.Limits.MaxRequestBodySize = RequestBytes;
                        options.Limits.MaxRequestLineSize = 2048;
                        options.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
                        options.Limits.MaxRequestHeaderCount = 32;
                        options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
                        options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(10);
                    })
                    .Configure(app => app.Run(HandleAsync)),
                options => options.SuppressEnvironmentConfiguration = true)
            .Build();
    }

    public int Port { get; }
    public Uri BaseAddress => new($"http://127.0.0.1:{Port}/");
    public IReadOnlyList<DeveloperApiLogEntry> RecentRequests => log.Reverse().ToArray();

    public static async Task<DeveloperApiHost> StartAsync(int port, IReadOnlyList<DeveloperApiModel> models,
        DeveloperApiAccess access, Func<DeveloperApiRequest, CancellationToken, Task<DeveloperApiCompletion>> completeAsync,
        CancellationToken cancellationToken = default)
    {
        if (!DeveloperApiAccess.ValidPort(port))
            throw new ArgumentOutOfRangeException(nameof(port), "Enter a port from 1024 to 65535.");
        var server = new DeveloperApiHost(port, models, access, completeAsync);
        try
        {
            await server.host.StartAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public void UpdateCatalog(IReadOnlyList<DeveloperApiModel> models) =>
        Volatile.Write(ref catalog, models.ToDictionary(model => model.Id, StringComparer.Ordinal));

    public async Task ProbeAsync(CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = BaseAddress,
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", probeCredential);
        using var response = await client.GetAsync("v1/models", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
            return;
        await stopped.CancelAsync().ConfigureAwait(false);
        try { await host.StopAsync().ConfigureAwait(false); }
        finally
        {
            if (host is IAsyncDisposable disposable)
                await disposable.DisposeAsync().ConfigureAwait(false);
            else
                host.Dispose();
            stopped.Dispose();
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var request = context.Request;
        var route = request.Path.Value switch
        {
            "/v1/models" => "Model list",
            "/v1/chat/completions" => "Completion",
            _ => "Unknown route"
        };
        var status = StatusCodes.Status500InternalServerError;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        try
        {
            var result = await RouteAsync(context).ConfigureAwait(false);
            status = result.Status;
            context.Response.StatusCode = status;
            await context.Response.WriteAsJsonAsync(result.Payload, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            status = StatusCodes.Status499ClientClosedRequest;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            context.Abort();
        }
        finally
        {
            log.Enqueue(new DeveloperApiLogEntry(DateTimeOffset.Now, route, status,
                (int)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds));
            while (log.Count > LogLimit)
                log.TryDequeue(out _);
        }
    }

    private async Task<(int Status, object Payload)> RouteAsync(HttpContext context)
    {
        var request = context.Request;
        var localAuthority = request.Host.Value == $"127.0.0.1:{Port}" ||
            string.Equals(request.Host.Value, $"localhost:{Port}", StringComparison.OrdinalIgnoreCase);
        if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress) || !localAuthority ||
            request.Headers.ContainsKey("Origin") || request.Headers.ContainsKey("Sec-Fetch-Site") ||
            request.Headers.ContainsKey("Sec-Fetch-Mode") || request.Headers.ContainsKey("Upgrade"))
            return Error(StatusCodes.Status403Forbidden, "This API accepts local desktop clients only.");
        if (stopped.IsCancellationRequested)
            return Error(StatusCodes.Status503ServiceUnavailable, "The local API is stopping.");

        var secret = ReadBearer(request.Headers.Authorization);
        var listing = HttpMethods.IsGet(request.Method) && request.Path.Value == "/v1/models";
        var probe = listing && secret is not null && CryptographicOperations.FixedTimeEquals(
            DeveloperApiAccess.HashSecret(probeCredential), DeveloperApiAccess.HashSecret(secret));
        var client = secret is null || probe ? null : access.Authenticate(secret);
        if (!probe && (client is null || client.Revocation.IsCancellationRequested))
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Error(StatusCodes.Status401Unauthorized, "Supply an active bearer token.");
        }
        if (request.QueryString.HasValue)
            return Error(StatusCodes.Status400BadRequest, "Use the path without query parameters.");
        if (!probe && !client!.TryTakeRequest())
        {
            context.Response.Headers.RetryAfter = "60";
            return Error(StatusCodes.Status429TooManyRequests, "This client reached its request quota. Wait a minute and try again.");
        }

        var models = Volatile.Read(ref catalog);
        var allowed = access.ModelIds;
        if (listing)
        {
            var inventory = allowed.Where(id => (probe || client!.Stored.ModelIds.Contains(id, StringComparer.Ordinal)) &&
                models.TryGetValue(id, out var model) && File.Exists(model.Path))
                .Select(id => new { id, @object = "model", owned_by = "arcanum", name = models[id].Name }).ToArray();
            return (StatusCodes.Status200OK, new { @object = "list", data = inventory });
        }
        if (!HttpMethods.IsPost(request.Method) || request.Path.Value != "/v1/chat/completions")
            return Error(StatusCodes.Status404NotFound, "Use GET /v1/models or POST /v1/chat/completions.");
        if (!request.HasJsonContentType())
            return Error(StatusCodes.Status415UnsupportedMediaType, "Send an application/json request body.");
        if (request.ContentLength > RequestBytes)
            return Error(StatusCodes.Status413PayloadTooLarge, "The request body exceeds 32 KiB.");

        using var read = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopped.Token, client!.Revocation.Token);
        read.CancelAfter(TimeSpan.FromSeconds(12));
        ChatInput? input;
        try
        {
            input = await JsonSerializer.DeserializeAsync<ChatInput>(request.Body, RequestJson, read.Token).ConfigureAwait(false);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Error(StatusCodes.Status413PayloadTooLarge, "The request body exceeds 32 KiB.");
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "Send a valid JSON completion request with the supported fields.");
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return CancellationError(client, StatusCodes.Status408RequestTimeout, "The request body took too long to arrive.");
        }

        if (input?.Model is not { Length: > 0 and <= 80 } id ||
            input.Messages is not { Length: > 0 and <= 32 } messages || input.Stream == true ||
            input.MaxTokens is < 1 or > MaxOutputTokens)
            return Error(StatusCodes.Status400BadRequest, "Supply a model ID, 1 to 32 messages, and a token limit from 1 to 512. Use stream=false.");
        if (!allowed.Contains(id, StringComparer.Ordinal) || !client.Stored.ModelIds.Contains(id, StringComparer.Ordinal) ||
            !models.TryGetValue(id, out var modelChoice) || !File.Exists(modelChoice.Path))
            return Error(StatusCodes.Status404NotFound, "The requested model is not available to this client.");
        var prompt = new List<PromptMessage>(messages.Length);
        foreach (var message in messages)
        {
            var role = message?.Role switch
            {
                "system" => ChatRole.System,
                "user" => ChatRole.User,
                "assistant" => ChatRole.Assistant,
                _ => (ChatRole?)null
            };
            if (role is null || string.IsNullOrWhiteSpace(message?.Content))
                return Error(StatusCodes.Status400BadRequest, "Use non-empty text with a system, user, or assistant role.");
            prompt.Add(new PromptMessage(role.Value, message.Content));
        }
        if (prompt[^1].Role != ChatRole.User)
            return Error(StatusCodes.Status400BadRequest, "End the request with a user message.");
        if (Interlocked.CompareExchange(ref generating, 1, 0) != 0)
            return Error(StatusCodes.Status429TooManyRequests, "A local API generation is already running.");

        using var generation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopped.Token, client.Revocation.Token);
        generation.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            generation.Token.ThrowIfCancellationRequested();
            var result = await completeAsync(new DeveloperApiRequest(client.Description.Name, modelChoice, prompt,
                input.MaxTokens ?? 256), generation.Token).ConfigureAwait(false);
            generation.Token.ThrowIfCancellationRequested();
            if (result.Text.Length > ResponseCharacters)
                return Error(StatusCodes.Status502BadGateway, "The worker returned a response beyond the local API limit.");
            return (StatusCodes.Status200OK, new
            {
                id = $"chatcmpl-{Guid.NewGuid():N}",
                @object = "chat.completion",
                created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                model = id,
                choices = new[] { new { index = 0, message = new { role = "assistant", content = result.Text },
                    finish_reason = result.FinishReason == "length" ? "length" : "stop" } }
            });
        }
        catch (DeveloperApiBusyException)
        {
            return Error(StatusCodes.Status429TooManyRequests, "The shared model worker is busy. Try again when the active session ends.");
        }
        catch (DeveloperApiModelUnavailableException)
        {
            return Error(StatusCodes.Status409Conflict, "Select this model in Chat before requesting a completion.");
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return CancellationError(client, StatusCodes.Status504GatewayTimeout, "The local worker stopped or reached the generation deadline.");
        }
        catch (Exception) when (!generation.IsCancellationRequested)
        {
            return Error(StatusCodes.Status502BadGateway, "The local model worker failed. Review the app's runtime diagnostics.");
        }
        finally
        {
            Volatile.Write(ref generating, 0);
        }
    }

    private (int, object) CancellationError(DeveloperApiAccess.ClientAccess client, int status, string message)
    {
        if (client.Revocation.IsCancellationRequested)
            return Error(StatusCodes.Status401Unauthorized, "The client token was revoked.");
        if (stopped.IsCancellationRequested)
            return Error(StatusCodes.Status503ServiceUnavailable, "The local API is stopping.");
        return Error(status, message);
    }

    private static string? ReadBearer(StringValues values)
    {
        if (values.Count != 1 || !AuthenticationHeaderValue.TryParse(values[0], out var auth) ||
            !string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || auth.Parameter is not { Length: 64 })
            return null;
        return auth.Parameter;
    }

    private static (int, object) Error(int status, string message) => (status, new { error = new { message } });

    private sealed record ChatInput(string? Model, ChatInputMessage?[]? Messages, int? MaxTokens, bool? Stream);
    private sealed record ChatInputMessage(string? Role, string? Content);
}
