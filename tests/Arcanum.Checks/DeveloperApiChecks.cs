using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Arcanum.Core;
using Arcanum.LocalServices;

internal static class DeveloperApiChecks
{
    public static async Task RunAsync()
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"arcanum-api-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        try
        {
            await CheckLoopbackProtocolAsync(scratch);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static async Task CheckLoopbackProtocolAsync(string scratch)
    {
        var preferencesPath = Path.Combine(scratch, "developer-api.json");
        var access = new DeveloperApiAccess(preferencesPath);
        var port = GetTestPort();
        var visibleModel = CreateModel("test-model");
        var hiddenModel = CreateModel("other-model");
        var catalog = new[] { visibleModel, hiddenModel };
        access.SaveSettings(port, [visibleModel.Id, hiddenModel.Id]);
        var token = access.CreateClient("Check client", [visibleModel.Id]);
        Require(!File.ReadAllText(preferencesPath).Contains(token.Secret, StringComparison.Ordinal),
            "The raw bearer credential was written to disk.");
        access = new DeveloperApiAccess(preferencesPath);
        Require(access.Port == port && access.ModelIds.SequenceEqual(new[] { visibleModel.Id, hiddenModel.Id }),
            "Saved API configuration or model scopes were lost.");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var generating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var generationCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await DeveloperApiHost.StartAsync(port, catalog, access, async (completion, cancellation) =>
        {
            Require(completion.ClientName == "Check client" && completion.Model.Path == visibleModel.Path,
                "The API did not resolve the client and model from their approved scope.");
            Require(completion.MaxTokens == 12 && completion.Messages is [PromptMessage { Role: ChatRole.User }],
                "The generation delegate received different input from the request.");
            if (completion.Messages[0].Text == "wait")
            {
                generating.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
                finally { generationCanceled.TrySetResult(); }
            }
            return new DeveloperApiCompletion("Offline reply.");
        }, deadline.Token);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/")
        };
        await host.ProbeAsync(deadline.Token);
        using (var denied = await client.GetAsync("v1/models", deadline.Token))
            Require(denied.StatusCode == HttpStatusCode.Unauthorized, "An anonymous client could list models.");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret);
        using (var models = await client.GetAsync("v1/models", deadline.Token))
        {
            var result = await models.Content.ReadAsStringAsync(deadline.Token);
            Require(models.StatusCode == HttpStatusCode.OK && result.Contains(visibleModel.Id, StringComparison.Ordinal) &&
                !result.Contains(hiddenModel.Id, StringComparison.Ordinal) && !result.Contains(scratch, StringComparison.Ordinal),
                "The model listing did not enforce client scope or exposed a local path.");
        }
        using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, "v1/models"))
        {
            wrongHost.Headers.Host = $"external.example:{port}";
            using var denied = await client.SendAsync(wrongHost, deadline.Token);
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "A non-loopback Host was accepted.");
        }
        using (var browser = new HttpRequestMessage(HttpMethod.Get, "v1/models"))
        {
            browser.Headers.Add("Origin", "https://external.example");
            using var denied = await client.SendAsync(browser, deadline.Token);
            Require(denied.StatusCode == HttpStatusCode.Forbidden, "A browser-origin call was accepted.");
        }
        using (var forbidden = await SendCompletionAsync(hiddenModel.Id, "out of scope"))
            Require(forbidden.StatusCode == HttpStatusCode.NotFound, "A client ran a model outside its scope.");
        using (var tools = await client.PostAsJsonAsync("v1/chat/completions", new
        {
            model = visibleModel.Id,
            messages = new[] { new { role = "user", content = "use tools" } },
            tools = new[] { new { type = "function" } }
        }, deadline.Token))
            Require(tools.StatusCode == HttpStatusCode.BadRequest, "The API accepted unsupported tool parameters.");
        using (var oversized = await SendCompletionAsync(visibleModel.Id, new string('a', 33_000)))
            Require(oversized.StatusCode == HttpStatusCode.RequestEntityTooLarge, "The request body limit was bypassed.");
        using (var completed = await SendCompletionAsync(visibleModel.Id, "reply"))
        {
            var result = await completed.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: deadline.Token);
            Require(completed.StatusCode == HttpStatusCode.OK &&
                result.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() == "Offline reply.",
                "A valid client could not receive a stateless completion.");
        }
        var inflight = SendCompletionAsync(visibleModel.Id, "wait");
        await generating.Task.WaitAsync(deadline.Token);
        using (var busy = await SendCompletionAsync(visibleModel.Id, "concurrent"))
            Require(busy.StatusCode == HttpStatusCode.TooManyRequests, "A client monopolized concurrent generation admission.");
        access.RevokeClient(token.Id);
        await generationCanceled.Task.WaitAsync(deadline.Token);
        using (var canceled = await inflight)
            Require(canceled.StatusCode == HttpStatusCode.Unauthorized, "Revoked in-flight work did not end as unauthorized.");
        using (var denied = await client.GetAsync("v1/models", deadline.Token))
            Require(denied.StatusCode == HttpStatusCode.Unauthorized, "The token remained usable after revocation.");
        Require(new DeveloperApiAccess(preferencesPath).Clients.Count == 0, "Revocation was not persisted.");
        await CheckClientQuotaAsync(access, client, visibleModel, deadline.Token);
        Require(host.RecentRequests.All(entry => !entry.ToString().Contains("Offline reply", StringComparison.Ordinal) &&
            !entry.ToString().Contains(token.Secret, StringComparison.Ordinal)), "The API log exposed request data.");

        DeveloperApiModel CreateModel(string id)
        {
            var path = Path.Combine(scratch, $"{id}.gguf");
            File.WriteAllText(path, "fixture");
            return new DeveloperApiModel(id, $"{id}.gguf", path);
        }

        Task<HttpResponseMessage> SendCompletionAsync(string model, string content) =>
            client.PostAsJsonAsync("v1/chat/completions", new
            {
                model, max_tokens = 12, messages = new[] { new { role = "user", content } }
            }, deadline.Token);
    }

    private static async Task CheckClientQuotaAsync(DeveloperApiAccess access, HttpClient client,
        DeveloperApiModel model, CancellationToken deadline)
    {
        var limited = access.CreateClient("Quota check", [model.Id]);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", limited.Secret);
        for (var index = 0; index < 12; index++)
        {
            using var response = await client.GetAsync("v1/models", deadline);
            Require(response.StatusCode == HttpStatusCode.OK, "The client was blocked inside its request quota.");
        }
        using (var denied = await client.GetAsync("v1/models", deadline))
            Require(denied.StatusCode == HttpStatusCode.TooManyRequests &&
                denied.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(60), "The client could exceed its request quota.");
        var unaffected = access.CreateClient("Independent quota check", [model.Id]);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", unaffected.Secret);
        File.Delete(model.Path);
        using var unaffectedResponse = await client.GetAsync("v1/models", deadline);
        var listing = await unaffectedResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: deadline);
        Require(unaffectedResponse.StatusCode == HttpStatusCode.OK && listing.GetProperty("data").GetArrayLength() == 0,
            "A second client inherited the quota limit or could still list a missing model.");
    }

    private static int GetTestPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
