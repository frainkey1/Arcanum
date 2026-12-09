using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Arcanum.LocalServices;
using Arcanum.ToolHost;

internal static class McpPluginChecks
{
    public static async Task RunStoreAsync(string scratch)
    {
        var directory = NewFixtureDirectory(scratch);
        var manager = new McpPluginManager(Path.Combine(directory, "manager"), executionAllowed: () => false);
        try
        {
            var first = CreateBundle(directory, "1.0.0", includeDependencies: false);
            var second = CreateBundle(directory, "1.0.1", includeDependencies: false);
            var added = await manager.ImportAsync(first);
            Require(!added.Enabled && !added.CanRollback && added.Version == "1.0.0",
                "A first import must be installed disabled with no rollback.");
            await RejectAsync<InvalidOperationException>(() => manager.ProbeAsync(added.Id), "paused");
            Require((await manager.SetEnabledAsync(added.Id, true)).Enabled, "Enabling the plugin should persist.");
            var updated = await manager.UpdateAsync(added.Id, second);
            Require(!updated.Enabled && updated.CanRollback && updated.Version == "1.0.1" && updated.Revision != added.Revision,
                "Updating should install a new disabled revision and keep the previous one.");
            var reopened = new McpPluginManager(Path.Combine(directory, "manager"), executionAllowed: () => false);
            Require(reopened.List().Single().Revision == updated.Revision, "The current revision must survive restart.");
            var restored = await reopened.RollbackAsync(added.Id);
            Require(restored.Revision == added.Revision && !restored.Enabled, "Rollback should restore the prior revision in a disabled state.");
            await reopened.RemoveAsync(added.Id);
            Require(reopened.List().Count == 0, "Removal should drop the installed entry.");

            var manual = await reopened.AddManualAsync("Manual fixture", "1.0.0", FixtureExecutable, ["--mcp-echo-fixture", "manual"]);
            Require(!manual.IsBundle && !manual.Enabled && manual.LaunchArguments.Count == 2,
                "Manual server setup should preserve launch arguments and default to disabled.");

            var invalid = Path.Combine(directory, "invalid.mcpb");
            using (var zip = ZipFile.Open(invalid, ZipArchiveMode.Create))
                Write(zip, "../escaped.txt", "unexpected");
            await RejectAsync<InvalidDataException>(() => reopened.ImportAsync(invalid), "unsafe relative path");
            Require(!Directory.EnumerateFiles(directory, "escaped.txt", SearchOption.AllDirectories).Any(),
                "A rejected archive must not write outside its staging directory.");
            var starterRoot = Path.Combine(directory, "starter");
            var starter = new McpPluginManager(starterRoot);
            var installed = await starter.InstallCatalogPluginAsync(McpOneClickCatalog.Find("Text Tools").Single().Id);
            Require(installed.IsBuiltIn && !installed.Enabled, "The starter is installed locally and begins disabled.");
            await starter.SetEnabledAsync(installed.Id, true);
            starter = new McpPluginManager(starterRoot);
            var saved = starter.List().Single();
            Require(saved.Enabled && saved.Revision == installed.Revision, "The starter installation survives restart.");
            var tool = (await starter.ListToolsAsync(saved.Id)).Single();
            var arguments = JsonSerializer.SerializeToElement(new { text = "Hello world\nA line" });
            var result = await starter.CallToolAsync(saved.Id, saved.Revision, tool.Name, arguments);
            Require(!result.IsError && result.Result.GetProperty("structuredContent").GetProperty("words").GetInt32() == 4,
                "The bundled text counter runs locally.");
            var paused = new McpPluginManager(starterRoot, executionAllowed: () => false);
            await RejectAsync<InvalidOperationException>(() => paused.CallToolAsync(saved.Id, saved.Revision, tool.Name, arguments), "paused");
            await starter.RemoveAsync(saved.Id);
            Require(starter.List().Count == 0, "Removing the starter clears its installation.");
            await CheckCatalogDownloadAsync(directory, first, added.Id);
            Console.WriteLine("MCP import, update, rollback, manual setup, archive validation, catalog download, and separate activation passed.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task CheckCatalogDownloadAsync(string directory, string bundle, string pluginId)
    {
        var bytes = await File.ReadAllBytesAsync(bundle);
        var manager = new McpPluginManager(Path.Combine(directory, "catalog-download"));
        var entry = new McpOneClickEntry(pluginId, "Catalog fixture", "Test the catalog install.", "Practical",
            "1.0.0", new Uri("https://github.com/localchat/test/releases/download/v1/fixture.mcpb"),
            Convert.ToHexString(SHA256.HashData(bytes)));
        using var blocked = new HttpClient(new BundleDownload(bytes, externalRedirect: true));
        await RejectAsync<InvalidDataException>(() => manager.InstallCatalogPluginAsync(entry, null, default, blocked),
            "unsupported host");
        using var download = new HttpClient(new BundleDownload(bytes, externalRedirect: false));
        await RejectAsync<InvalidDataException>(
            () => manager.InstallCatalogPluginAsync(entry with { Sha256 = new string('a', 64) }, null, default, download),
            "checksum");
        Require(manager.List().Count == 0, "A failed catalog download must leave the catalog unchanged.");
        var installed = await manager.InstallCatalogPluginAsync(entry, null, default, download);
        Require(!installed.Enabled && installed.Id == pluginId, "Catalog installation must leave activation to the user.");
        var activated = await manager.SetEnabledAsync(pluginId, true);
        Require(activated.Enabled && manager.List().Single().Enabled, "Activation is a separate persisted action.");

        var zipPath = Path.Combine(directory, "native-release.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            zip.CreateEntryFromFile(FixtureExecutable, "release/fixture.exe");
        var zipBytes = await File.ReadAllBytesAsync(zipPath);
        using var native = new HttpClient(new BundleDownload(zipBytes, externalRedirect: false));
        var release = new McpOneClickEntry("catalog-native-fixture", "Native fixture", "Prebuilt release.", "Practical",
            "1.0.0", new Uri("https://github.com/localchat/test/releases/download/v1/fixture.zip"),
            Convert.ToHexString(SHA256.HashData(zipBytes)), Recipe: new("windows-zip", "release/fixture.exe"));
        await RejectAsync<InvalidDataException>(() => manager.InstallCatalogPluginAsync(
            release with { Recipe = new("windows-zip", "../fixture.exe") }, null, default, native), "unsafe relative path");
        var installedZip = await manager.InstallCatalogPluginAsync(release, null, default, native);
        Require(!installedZip.Enabled && installedZip.Id == release.Id && installedZip.Executable == "fixture.exe",
            "A pinned Windows ZIP should install its exact console executable and begin disabled.");
    }

    private sealed class BundleDownload(byte[] bytes, bool externalRedirect) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri(externalRedirect ? "https://example.com/fixture.mcpb" :
                    "https://release-assets.githubusercontent.com/fixture.mcpb");
                return Task.FromResult(redirect);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }

    public static async Task QualifyCatalogAsync(string scratch, bool packageSmoke)
    {
        var directory = NewFixtureDirectory(scratch);
        var manager = new McpPluginManager(directory);
        var skipped = new List<string>();
        var failures = new List<string>();
        foreach (var entry in McpOneClickCatalog.Find("").Where(entry => entry.Recipe is not null))
        {
            if (!McpOneClickCatalog.CanInstall(entry))
            {
                skipped.Add(entry.Name);
                continue;
            }
            try
            {
                var plugin = await manager.InstallCatalogPluginAsync(entry.Id);
                Require(!plugin.Enabled, "Installation should leave the plugin disabled.");
                plugin = await manager.SetEnabledAsync(plugin.Id, true);
                var (tool, arguments, expected) = entry.Id switch
                {
                    "catalog-arithma" => ("evaluate", JsonSerializer.SerializeToElement(new { expression = "2 + 2" }), "4"),
                    "catalog-sequential-thinking" => ("sequentialthinking", JsonSerializer.SerializeToElement(new
                    {
                        thought = "Compare the two options.", thoughtNumber = 1, totalThoughts = 1, nextThoughtNeeded = false
                    }), "thoughtNumber"),
                    "catalog-time" => ("get_current_time", JsonSerializer.SerializeToElement(new { timezone = "UTC" }), "UTC"),
                    _ => throw new InvalidOperationException("Add a representative tool call for " + entry.Name)
                };

                McpToolResult result;
                if (packageSmoke)
                {
                    // This mode is diagnostic only. Production always uses AppContainer.
                    var installed = Path.Combine(directory, "revisions", plugin.Revision);
                    var command = new ProcessStartInfo(Path.Combine(installed, plugin.Executable))
                    {
                        UseShellExecute = false,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        WorkingDirectory = installed
                    };
                    foreach (var argument in plugin.LaunchArguments)
                        command.ArgumentList.Add(argument);
                    using var process = Process.Start(command) ?? throw new InvalidOperationException("The plugin did not start.");
                    var errors = process.StandardError.ReadToEndAsync();
                    try
                    {
                        result = await Task.Run(() =>
                        {
                            var stdio = new McpStdio(process.StandardInput.BaseStream, process.StandardOutput.BaseStream);
                            Require(stdio.Initialize() && stdio.ListTools().Any(item => item.Name == tool),
                                "The representative tool is missing.");
                            return stdio.CallTool(tool, arguments);
                        }).WaitAsync(TimeSpan.FromSeconds(20));
                    }
                    catch (Exception error)
                    {
                        if (process.HasExited)
                        {
                            var diagnostic = await errors;
                            throw new InvalidOperationException(diagnostic[..Math.Min(diagnostic.Length, 1500)], error);
                        }
                        throw;
                    }
                    finally
                    {
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                    }
                }
                else
                {
                    try
                    {
                        Require((await manager.ListToolsAsync(plugin.Id)).Any(item => item.Name == tool),
                            "The representative tool is missing.");
                        result = await manager.CallToolAsync(plugin.Id, plugin.Revision, tool, arguments);
                    }
                    catch (Exception) when (entry.Id == "catalog-sequential-thinking")
                    {
                        await ReportNodeIsolationAsync(directory, plugin);
                        throw;
                    }
                }

                Require(!result.IsError && result.Result.GetRawText().Contains(expected, StringComparison.OrdinalIgnoreCase),
                    "The representative tool returned an unexpected result.");
                Console.WriteLine($"{entry.Name} {entry.Version}: installed, activated, and tool call passed{(packageSmoke ? " (package smoke)" : "")}.");
            }
            catch (Exception error)
            {
                failures.Add($"{entry.Name}: {error.GetBaseException().Message}");
                Console.WriteLine($"{entry.Name}: {error.Message}");
            }
        }

        if (skipped.Count > 0)
            Console.WriteLine("Skipped for architecture: " + string.Join(", ", skipped));
        if (failures.Count > 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }

    private static async Task ReportNodeIsolationAsync(string directory, McpPlugin plugin)
    {
        var revision = Path.Combine(directory, "revisions", plugin.Revision);
        var executable = Path.Combine(revision, plugin.Executable);
        var timeout = TimeSpan.FromSeconds(8);
        try
        {
            using var sandbox = new AppContainerSession(revision);
            var version = await sandbox.RunAsync(executable, ["--version"], timeout);
            Console.WriteLine($"Isolated Node version probe (0x{version.ExitCode:X8}): {version.Output.Trim()}");
            var startup = await sandbox.RunAsync(executable, plugin.LaunchArguments, timeout);
            Console.WriteLine($"Isolated Node server with closed input (0x{startup.ExitCode:X8}): {startup.Output.Trim()}");

        }
        catch (Exception error)
        {
            Console.WriteLine($"Isolated Node diagnostic failed: {error.Message}");
        }
    }

    public static async Task RunIsolatedAsync(string scratch)
    {
        var directory = NewFixtureDirectory(scratch);
        try
        {
            var manager = new McpPluginManager(Path.Combine(directory, "manager"));
            var bundle = CreateBundle(directory, "1.0.0", includeDependencies: true);
            var plugin = await manager.ImportAsync(bundle);
            await RejectAsync<InvalidOperationException>(() => manager.ListToolsAsync(plugin.Id), "Enable the plugin");
            var diagnosticTools = await manager.ProbeAsync(plugin.Id);
            Require(diagnosticTools.Single().Name == "echo", "The disabled-server diagnostic should discover the benign echo tool.");
            plugin = await manager.SetEnabledAsync(plugin.Id, true);
            var tools = await manager.ListToolsAsync(plugin.Id);
            Require(tools.Single().InputSchema.GetProperty("type").GetString() == "object",
                "The isolated tool discovery should return the echo tool's JSON input schema.");
            using var input = JsonDocument.Parse("""{"text":"benign stdio round trip"}""");
            await RejectAsync<InvalidOperationException>(
                () => manager.CallToolAsync(plugin.Id, new string('0', 64), "echo", input.RootElement), "revision changed");
            var result = await manager.CallToolAsync(plugin.Id, plugin.Revision, "echo", input.RootElement);
            Require(!result.IsError &&
                result.Result.GetProperty("content")[0].GetProperty("text").GetString() == "1.0.0: benign stdio round trip",
                "A pinned call should return the echo fixture's result through isolated stdin/stdout.");
            var hostBinary = Directory.GetFiles(Path.Combine(directory, "manager", "revisions"), "*.exe", SearchOption.AllDirectories).Single();
            File.AppendAllText(hostBinary, "tampered fixture");
            await RejectAsync<InvalidDataException>(
                () => manager.CallToolAsync(plugin.Id, plugin.Revision, "echo", input.RootElement), "files changed");
            Console.WriteLine("MCP stdio initialized, listed tools, called echo in isolation, and rejected stale or tampered revisions.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task RunFixtureAsync(string version)
    {
        Console.Error.WriteLine("Echo fixture diagnostics");
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var message = JsonDocument.Parse(line);
            var root = message.RootElement;
            var method = root.GetProperty("method").GetString();
            if (!root.TryGetProperty("id", out var id))
                continue;
            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "Arcanum Echo Fixture", version }
                },
                "tools/list" => new
                {
                    tools = new[]
                    {
                        new
                        {
                            name = "echo",
                            description = "Returns the supplied fixture text.",
                            inputSchema = new { type = "object", properties = new { text = new { type = "string" } } }
                        }
                    }
                },
                "tools/call" => new
                {
                    content = new[]
                    {
                        new
                        {
                            type = "text",
                            text = $"{version}: {root.GetProperty("params").GetProperty("arguments").GetProperty("text").GetString()}"
                        }
                    }
                },
                _ => throw new InvalidDataException("Unexpected fixture method.")
            };
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
        }
    }

    private static string FixtureExecutable => Path.ChangeExtension(typeof(McpPluginChecks).Assembly.Location, ".exe");

    private static string CreateBundle(string directory, string version, bool includeDependencies)
    {
        var path = Path.Combine(directory, $"echo-{version}.mcpb");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var executable = Path.GetFileName(FixtureExecutable);
        zip.CreateEntryFromFile(FixtureExecutable, executable, CompressionLevel.NoCompression);
        if (includeDependencies)
        {
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories)
                .Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)))
                zip.CreateEntryFromFile(file, Path.GetRelativePath(AppContext.BaseDirectory, file), CompressionLevel.Fastest);
        }
        Write(zip, "manifest.json", JsonSerializer.Serialize(new
        {
            manifest_version = "0.3",
            name = "arcanum-echo-fixture",
            description = "Benign MCP integration test fixture.",
            author = new { name = "Arcanum Checks" },
            version,
            server = new
            {
                type = "binary",
                entry_point = executable,
                mcp_config = new { command = "${__dirname}/" + executable, args = new[] { "--mcp-echo-fixture", version } }
            }
        }));
        return path;
    }

    private static void Write(ZipArchive zip, string entry, string content)
    {
        using var stream = zip.CreateEntry(entry).Open();
        using var writer = new StreamWriter(stream);
        writer.Write(content);
    }

    private static string NewFixtureDirectory(string scratch) =>
        Directory.CreateDirectory(Path.Combine(Path.GetFullPath(scratch), $"mcp-check-{Guid.NewGuid():N}")).FullName;

    private static async Task RejectAsync<T>(Func<Task> action, string expectedMessage) where T : Exception
    {
        try { await action(); }
        catch (T error) when (error.Message.Contains(expectedMessage, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException($"The MCP fixture did not report {expectedMessage}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
