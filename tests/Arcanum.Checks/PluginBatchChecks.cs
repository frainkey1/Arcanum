using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arcanum.LocalServices;

internal static partial class PluginBatchChecks
{
    private sealed record Candidate(McpOneClickEntry Entry, string? Tool, JsonElement Arguments, string? ExpectedText);

    [GeneratedRegex(@"\Acatalog-[a-z0-9]+(?:-[a-z0-9]+)*\z")]
    private static partial Regex CatalogId();

    public static async Task RunAsync(string manifest, string approved, string scratch, bool allowProbeOnly = false)
    {
        var candidates = JsonSerializer.Deserialize<Candidate[]>(await File.ReadAllTextAsync(manifest))
            ?? throw new InvalidDataException("The plugin batch is missing.");
        if (candidates.Length == 0 ||
            candidates.Select(item => item.Entry.Id).Distinct(StringComparer.Ordinal).Count() != candidates.Length ||
            candidates.Any(item => !CatalogId().IsMatch(item.Entry.Id) ||
                item.Entry.Recipe is null || item.Entry.Version is not { Length: > 0 } ||
                item.Entry.Category is not ("Practical" or "Popular") ||
                ((item.Tool is not null || !allowProbeOnly) &&
                    (string.IsNullOrWhiteSpace(item.Tool) || item.Arguments.ValueKind != JsonValueKind.Object ||
                     string.IsNullOrWhiteSpace(item.ExpectedText)))))
            throw new InvalidDataException("Every batch entry needs a unique catalog ID, pinned recipe, category, and representative tool check.");

        // Check the host before downloading packages, using the same filesystem,
        // stdio and loopback checks as the desktop sandbox verification.
        await IsolationChecks.RunAsync(scratch);
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(scratch), $"batch-{Guid.NewGuid():N}")).FullName;
        var observed = new Dictionary<string, IReadOnlyList<McpTool>>(StringComparer.Ordinal);
        var cacheDirectory = Environment.GetEnvironmentVariable("ARCANUM_QUALIFICATION_ARCHIVES");
        using var download = string.IsNullOrWhiteSpace(cacheDirectory) ? null : new HttpClient(
            new ArchiveCache(cacheDirectory) { AllowAutoRedirect = false, UseCookies = false });
        try
        {
            var manager = new McpPluginManager(directory);
            var passed = new List<McpOneClickEntry>();
            foreach (var candidate in candidates)
            {
                var entry = candidate.Entry;
                McpPlugin? plugin = null;
                try
                {
                    if (!McpOneClickCatalog.CanInstall(entry))
                    {
                        Console.WriteLine($"SKIP {entry.Id} {entry.Version}: unsupported Windows hardware.");
                        continue;
                    }

                    plugin = await manager.InstallCatalogPluginAsync(entry, progress: null, CancellationToken.None, download);
                    if (plugin.Enabled)
                        throw new InvalidOperationException("Install activated the plugin.");
                    plugin = await manager.SetEnabledAsync(plugin.Id, true);
                    var tools = await manager.ListToolsAsync(plugin.Id);
                    if (!plugin.Enabled || tools.Count == 0)
                        throw new InvalidOperationException("The activated plugin did not expose any tools.");
                    if (candidate.Tool is not { } expectedTool)
                    {
                        observed[entry.Id] = tools;
                        Console.WriteLine($"PROBE {entry.Id} {entry.Version}: {JsonSerializer.Serialize(tools.Select(tool => tool.Name).Take(25))}");
                        continue;
                    }
                    if (!tools.Any(tool => tool.Name == expectedTool))
                        throw new InvalidOperationException("The activated plugin did not expose the expected tool.");
                    var reply = await manager.CallToolAsync(plugin.Id, plugin.Revision, expectedTool, candidate.Arguments);
                    if (reply.IsError || !ContainsText(reply.Result, candidate.ExpectedText!))
                        throw new InvalidOperationException("The tool did not return the expected result.");
                    passed.Add(entry);
                    Console.WriteLine($"PASS {entry.Id} {entry.Version}: {candidate.Tool}");
                }
                catch (Exception error)
                {
                    Console.WriteLine($"FAIL {entry.Id} {entry.Version}: {error.Message}");
                }
                finally
                {
                    if (plugin is not null)
                        await manager.RemoveAsync(plugin.Id);
                }
            }

            // This is a release artifact for review. The desktop catalog is never modified by qualification.
            var output = Path.GetFullPath(approved);
            var pending = output + $".{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(pending, JsonSerializer.Serialize(passed, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(pending, output, overwrite: true);
            }
            finally
            {
                File.Delete(pending);
            }
            if (allowProbeOnly)
                await File.WriteAllTextAsync(output + ".tools.json", JsonSerializer.Serialize(observed));
            Console.WriteLine($"Passed {passed.Count} of {candidates.Length}. Qualified recipes written to {output}.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ArchiveCache(string directory) : HttpClientHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.RequestUri!.AbsoluteUri)));
            var path = Path.Combine(directory, key);
            return File.Exists(path)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) })
                : base.SendAsync(request, cancellationToken);
        }
    }

    private static bool ContainsText(JsonElement element, string expected) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()?.Contains(expected, StringComparison.Ordinal) == true,
        JsonValueKind.Number => element.GetRawText() == expected,
        JsonValueKind.Array => element.EnumerateArray().Any(item => ContainsText(item, expected)),
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsText(property.Value, expected)),
        _ => false
    };
}
