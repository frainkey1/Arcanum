using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Arcanum.ToolHost;

namespace Arcanum.LocalServices;

public sealed record McpPlugin(string Id, string Name, string Version, string Revision, bool Enabled, bool CanRollback,
    bool IsBundle, string Executable, IReadOnlyList<string> LaunchArguments, string? LoopbackEndpoint = null)
{
    public bool IsBuiltIn => Id == BundledTextTools.Id;
    public bool IsCatalogManaged => Id.StartsWith("catalog-", StringComparison.Ordinal);
}

public sealed class McpPluginManager
{
    private static readonly TimeSpan ServerTimeout = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim operations = new(1, 1);
    private readonly Func<bool> executionAllowed;
    private readonly object activity = new();
    private CancellationTokenSource? activeExecution;
    private string? activePluginId;
    private readonly string root;
    private readonly string catalogPath;

    public McpPluginManager(string root, Func<bool>? executionAllowed = null)
    {
        this.root = Path.GetFullPath(root);
        catalogPath = Path.Combine(this.root, "installed.json");
        this.executionAllowed = executionAllowed ?? (() => true);
    }

    public bool IsExecutionAllowed => executionAllowed();

    public void CancelRunning(string? pluginId = null)
    {
        CancellationTokenSource? running;
        lock (activity)
            running = pluginId is null || activePluginId == pluginId ? activeExecution : null;
        try { running?.Cancel(); }
        catch (ObjectDisposedException) { /* The operation has already ended. */ }
    }

    public IReadOnlyList<McpPlugin> List() => ReadCatalog().Values.Select(ToPlugin)
        .OrderBy(plugin => plugin.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public Task<McpPlugin> InstallTextToolsAsync(CancellationToken cancellationToken = default) =>
        UseStore(() =>
        {
            var catalog = ReadCatalog();
            if (catalog.TryGetValue(BundledTextTools.Id, out var installed))
                return ToPlugin(installed);
            var entry = new Entry(BundledTextTools.Id, BundledTextTools.Revision, null, false);
            catalog.Add(entry.Id, entry);
            SaveCatalog(catalog);
            return ToPlugin(entry);
        }, cancellationToken);

    public Task<McpPlugin> InstallCatalogPluginAsync(string id, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) =>
        InstallCatalogPluginAsync(McpOneClickCatalog.Get(id), progress, cancellationToken, download: null);

    internal async Task<McpPlugin> InstallCatalogPluginAsync(McpOneClickEntry entry, IProgress<int>? progress,
        CancellationToken cancellationToken, HttpClient? download)
    {
        var id = entry.Id;
        if (id == BundledTextTools.Id)
            return await InstallTextToolsAsync(cancellationToken).ConfigureAwait(false);
        if (List().FirstOrDefault(plugin => plugin.Id == id) is { } installed)
            return installed;
        var temporary = NewStagingDirectory();
        var bundle = Path.Combine(temporary, "download.mcpb");
        try
        {
            if (entry.Recipe is { } recipe)
            {
                var prepared = Path.Combine(temporary, "prepared");
                Directory.CreateDirectory(prepared);
                var runtimeCache = Path.Combine(root, "catalog-runtimes");
                VerifyUnlinkedDirectories(new DirectoryInfo(runtimeCache));
                var launch = await McpDistributionInstaller.PrepareAsync(entry, recipe, temporary, prepared,
                    runtimeCache, progress, cancellationToken, download).ConfigureAwait(false);
                return await UseStore(() => ReadCatalog().TryGetValue(id, out var current) ? ToPlugin(current) :
                    Install(staged =>
                    {
                        McpPluginFiles.CopySnapshot(prepared, staged, cancellationToken, McpPluginFiles.CatalogFileLimit);
                        return launch;
                    }, updatingId: null, catalogId: id), cancellationToken).ConfigureAwait(false);
            }

            await McpCatalogDownload.SaveAsync(entry, bundle, progress, cancellationToken, download).ConfigureAwait(false);
            return await UseStore(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var catalog = ReadCatalog();
                if (catalog.TryGetValue(id, out var existing))
                    return ToPlugin(existing);
                return Install(staged =>
                {
                    var launch = McpPluginFiles.ExtractBundle(bundle, staged);
                    if ("bundle-" + launch.Name.ToLowerInvariant() != id || launch.Version != entry.Version)
                        throw new InvalidDataException("The bundle identity did not match its catalog entry.");
                    return launch;
                }, null);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectory(temporary);
        }
    }

    public Task<McpPlugin> ImportAsync(string package, CancellationToken cancellationToken = default) =>
        UseStore(() => Install(staged => McpPluginFiles.ExtractBundle(package, staged), null), cancellationToken);

    public Task<McpPlugin> AddManualAsync(string name, string version, string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        var launchArguments = arguments.ToArray();
        return UseStore(() => Install(staged => McpPluginFiles.CopyManual(executable, name, version, launchArguments, staged),
            null), cancellationToken);
    }

    public Task<McpPlugin> AddLoopbackAsync(string name, string address, CancellationToken cancellationToken = default)
    {
        var endpoint = McpLoopbackHttp.ParseEndpoint(address).AbsoluteUri;
        var displayName = McpPluginFiles.BoundedText(name, "plugin name", 128);
        return UseStore(() =>
        {
            var catalog = ReadCatalog();
            var installed = catalog.Values.FirstOrDefault(entry => entry.Current.Launch.LoopbackEndpoint == endpoint);
            if (installed is not null)
                return ToPlugin(installed);
            var launch = new McpLaunch(displayName, displayName, "HTTP", endpoint, [], false, endpoint);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(launch)));
            var entry = new Entry($"loopback-{Guid.NewGuid():N}", new McpRevision(digest, launch), null, false);
            catalog.Add(entry.Id, entry);
            SaveCatalog(catalog);
            return ToPlugin(entry);
        }, cancellationToken);
    }

    public Task<McpPlugin> UpdateAsync(string pluginId, string file, string? manualVersion = null,
        IReadOnlyList<string>? manualArguments = null, CancellationToken cancellationToken = default)
    {
        if (pluginId == BundledTextTools.Id || pluginId.StartsWith("catalog-", StringComparison.Ordinal))
            throw new InvalidOperationException("Use the published plugin catalog to install a new catalog revision.");
        var launchArguments = manualArguments?.ToArray();
        return UseStore(() =>
        {
            var current = GetEntry(ReadCatalog(), pluginId).Current.Launch;
            if (current.LoopbackEndpoint is not null)
                throw new InvalidOperationException("Remove and reconnect the local MCP server to change its address.");
            return Install(staged => current.IsBundle ? McpPluginFiles.ExtractBundle(file, staged)
                : McpPluginFiles.CopyManual(file, current.Name, manualVersion ?? current.Version,
                    launchArguments ?? current.Arguments, staged), pluginId);
        }, cancellationToken);
    }

    public Task<McpPlugin> SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (!enabled)
            CancelRunning(pluginId);
        return UseStore(() =>
        {
            var catalog = ReadCatalog();
            var entry = GetEntry(catalog, pluginId) with { Enabled = enabled };
            catalog[pluginId] = entry;
            SaveCatalog(catalog);
            return ToPlugin(entry);
        }, cancellationToken);
    }

    public Task<McpPlugin> RollbackAsync(string pluginId, CancellationToken cancellationToken = default) =>
        UseStore(() =>
        {
            var catalog = ReadCatalog();
            var entry = GetEntry(catalog, pluginId);
            var previous = entry.Previous ?? throw new InvalidOperationException("No previous plugin revision is installed.");
            var restored = new Entry(entry.Id, previous, entry.Current, false);
            catalog[pluginId] = restored;
            SaveCatalog(catalog);
            return ToPlugin(restored);
        }, cancellationToken);

    public Task RemoveAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        CancelRunning(pluginId);
        return UseStore(() =>
        {
            var catalog = ReadCatalog();
            var entry = GetEntry(catalog, pluginId);
            catalog.Remove(pluginId);
            SaveCatalog(catalog);
            if (entry.Id != BundledTextTools.Id && entry.Current.Launch.LoopbackEndpoint is null)
            {
                RemoveUnusedRevision(catalog, entry.Current);
                RemoveUnusedRevision(catalog, entry.Previous);
            }
            return true;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<McpTool>> ListToolsAsync(string pluginId, CancellationToken cancellationToken = default) =>
        ReadServerAsync(pluginId, expectedRevision: null, requireEnabled: true, Discover, () => BundledTextTools.Tools, cancellationToken);

    public Task<IReadOnlyList<McpTool>> ProbeAsync(string pluginId, CancellationToken cancellationToken = default) =>
        ReadServerAsync(pluginId, expectedRevision: null, requireEnabled: false, Discover, () => BundledTextTools.Tools, cancellationToken);

    public Task<McpToolResult> CallToolAsync(string pluginId, string expectedRevision, string toolName, JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRevision);
        if (arguments.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(arguments.GetRawText()) > 32 * 1024)
            throw new InvalidDataException("MCP arguments must be a JSON object no larger than 32 KB.");
        var approvedArguments = arguments.Clone();
        return ReadServerAsync(pluginId, expectedRevision, requireEnabled: true, stdio =>
        {
            if (!Discover(stdio).Any(tool => string.Equals(tool.Name, toolName, StringComparison.Ordinal)))
                throw new InvalidOperationException("The MCP server no longer advertises the approved tool.");
            return stdio.CallTool(toolName, approvedArguments);
        }, () => BundledTextTools.Call(toolName, approvedArguments), cancellationToken);
    }

    private static IReadOnlyList<McpTool> Discover(McpStdio stdio) =>
        stdio.Initialize() ? stdio.ListTools() : [];

    private async Task<T> ReadServerAsync<T>(string pluginId, string? expectedRevision, bool requireEnabled,
        Func<McpStdio, T> operation, Func<T> runBuiltIn, CancellationToken cancellationToken)
    {
        CheckExecutionAllowed();
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (activity)
        {
            activeExecution = lease;
            activePluginId = pluginId;
        }
        var executionToken = lease.Token;
        try
        {
            return await Task.Run(async () =>
            {
                var entry = GetEntry(ReadCatalog(), pluginId);
                if (requireEnabled && !entry.Enabled)
                    throw new InvalidOperationException("Enable the plugin in Plugin Manager before using its tools.");
                var revision = entry.Current;
                if (expectedRevision is not null && !string.Equals(expectedRevision, revision.Digest, StringComparison.Ordinal))
                    throw new InvalidOperationException("The plugin revision changed. Review the new revision before using it.");
                if (pluginId == BundledTextTools.Id)
                {
                    CheckExecutionAllowed();
                    executionToken.ThrowIfCancellationRequested();
                    return runBuiltIn();
                }
                if (revision.Launch.LoopbackEndpoint is { } endpoint)
                {
                    CheckExecutionAllowed();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(executionToken);
                    timeout.CancelAfter(ServerTimeout);
                    try
                    {
                        var http = new McpLoopbackHttp(McpLoopbackHttp.ParseEndpoint(endpoint), timeout.Token);
                        return operation(new McpStdio(null, null, http));
                    }
                    catch (System.Net.Http.HttpRequestException error)
                    {
                        throw new InvalidOperationException("Could not reach the local MCP server. Start its tray app and check the address.", error);
                    }
                    catch (OperationCanceledException) when (!executionToken.IsCancellationRequested)
                    {
                        throw new InvalidOperationException("The local MCP server timed out.");
                    }
                }
                var staged = NewStagingDirectory();
                try
                {
                    var installed = RevisionPath(revision.Digest);
                    VerifyUnlinkedDirectories(new DirectoryInfo(installed));
                    var fileLimit = pluginId.StartsWith("catalog-", StringComparison.Ordinal)
                        ? McpPluginFiles.CatalogFileLimit : McpPluginFiles.FileLimit;
                    McpPluginFiles.CopySnapshot(installed, staged, executionToken, fileLimit);
                    var digest = McpPluginFiles.ComputeDigest(staged, revision.Launch, fileLimit);
                    if (!string.Equals(digest, revision.Digest, StringComparison.Ordinal))
                        throw new InvalidDataException("The installed MCP plugin files changed. Reinstall the plugin from its source file.");
                    CheckExecutionAllowed();
                    executionToken.ThrowIfCancellationRequested();
                    var executable = Path.Combine(staged, McpPluginFiles.RelativePath(revision.Launch.Executable));
                    var arguments = revision.Launch.Arguments.Select(argument =>
                        argument.Replace(McpPluginFiles.BundleDirectory, staged, StringComparison.Ordinal)).ToArray();
                    // Older Node catalog snapshots recorded just the script path.
                    // Keep the verified revision and apply the current launcher for that exact release.
                    if (arguments is [var script] &&
                        string.Equals(revision.Launch.Executable, "node.exe", StringComparison.OrdinalIgnoreCase) &&
                        McpOneClickCatalog.FindById(pluginId) is { Version: var catalogVersion, Recipe: { Kind: "node" } recipe } &&
                        revision.Launch.Version == catalogVersion && script == McpPluginFiles.RelativePath(recipe.Entrypoint))
                        arguments = McpDistributionInstaller.NodeArguments(recipe, script);
                    try
                    {
                        using var isolation = new AppContainerSession(staged);
                        return await isolation.ExchangeAsync(executable, arguments,
                            (input, output) => operation(new McpStdio(input, output)), ServerTimeout, executionToken)
                            .ConfigureAwait(false);
                    }
                    catch (Win32Exception error)
                    {
                        var detail = new Win32Exception(error.NativeErrorCode).Message;
                        throw new InvalidOperationException($"{error.Message} (Windows error {error.NativeErrorCode}: {detail})", error);
                    }
                }
                finally
                {
                    DeleteDirectory(staged);
                }
            }, executionToken).ConfigureAwait(false);
        }
        finally
        {
            lock (activity)
            {
                activeExecution = null;
                activePluginId = null;
            }
            operations.Release();
        }
    }

    private void CheckExecutionAllowed()
    {
        if (!IsExecutionAllowed)
            throw new InvalidOperationException("Plugin execution is paused. Enable Local plugins in Settings → Permissions.");
    }

    private McpPlugin Install(Func<string, McpLaunch> stage, string? updatingId, string? catalogId = null)
    {
        var catalog = ReadCatalog();
        var staged = NewStagingDirectory();
        try
        {
            var launch = stage(staged);
            var fileLimit = catalogId is null ? McpPluginFiles.FileLimit : McpPluginFiles.CatalogFileLimit;
            var digest = McpPluginFiles.ComputeDigest(staged, launch, fileLimit);
            var id = updatingId ?? catalogId ??
                (launch.IsBundle ? "bundle-" + launch.Name.ToLowerInvariant() : $"manual-{Guid.NewGuid():N}");
            var current = updatingId is null ? null : GetEntry(catalog, updatingId);
            if (current is null && catalog.ContainsKey(id))
                throw new InvalidOperationException("This plugin is already installed. Use Update from file to install another revision.");
            if (current is not null && (current.Current.Launch.IsBundle != launch.IsBundle ||
                !string.Equals(current.Current.Launch.Name, launch.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Choose an update for the selected MCP plugin.");
            if (current?.Current.Digest == digest)
                return ToPlugin(current);
            var installed = RevisionPath(digest);
            VerifyUnlinkedDirectories(new DirectoryInfo(installed));
            if (!Directory.Exists(installed))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
                Directory.Move(staged, installed);
            }
            else if (!string.Equals(McpPluginFiles.ComputeDigest(installed, launch, fileLimit), digest, StringComparison.Ordinal))
            {
                throw new InvalidDataException("An installed revision with this identity is damaged. Remove it before reinstalling.");
            }
            var entry = new Entry(id, new McpRevision(digest, launch), current?.Current, false);
            catalog[id] = entry;
            try
            {
                SaveCatalog(catalog);
            }
            catch
            {
                catalog.Remove(id);
                if (current is not null)
                    catalog[id] = current;
                RemoveUnusedRevision(catalog, entry.Current);
                throw;
            }
            RemoveUnusedRevision(catalog, current?.Previous);
            return ToPlugin(entry);
        }
        finally
        {
            DeleteDirectory(staged);
        }
    }

    private Dictionary<string, Entry> ReadCatalog()
    {
        try
        {
            VerifyUnlinkedDirectories(new DirectoryInfo(root));
            if ((File.GetAttributes(catalogPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The plugin catalog cannot be a filesystem link.");
            using var stream = File.Open(catalogPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 1024 * 1024)
                throw new InvalidDataException("The plugin catalog exceeds its size limit.");
            var entries = JsonSerializer.Deserialize<Entry[]>(stream)
                ?? throw new InvalidDataException("The plugin catalog is invalid.");
            if (entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Id) ||
                !ValidRevision(entry.Current) || entry.Previous is not null && !ValidRevision(entry.Previous)) ||
                entries.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() != entries.Length)
                throw new InvalidDataException("The plugin catalog contains an invalid installation.");
            return entries.ToDictionary(entry => entry.Id, entry => entry.Id == BundledTextTools.Id
                ? entry with { Current = BundledTextTools.Revision, Previous = null }
                : entry, StringComparer.Ordinal);
        }
        catch (FileNotFoundException) { return new(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return new(StringComparer.Ordinal); }
    }

    private static bool ValidRevision(McpRevision? revision) =>
        revision is not null && IsDigest(revision.Digest) && revision.Launch is { } launch &&
        !string.IsNullOrWhiteSpace(launch.Name) && !string.IsNullOrWhiteSpace(launch.DisplayName) &&
        !string.IsNullOrWhiteSpace(launch.Version) && !string.IsNullOrWhiteSpace(launch.Executable) &&
        launch.Arguments is not null && launch.Arguments.All(argument => argument is not null);

    private void SaveCatalog(Dictionary<string, Entry> entries)
    {
        VerifyUnlinkedDirectories(new DirectoryInfo(root));
        Directory.CreateDirectory(root);
        var temp = Path.Combine(root, $"catalog-{Guid.NewGuid():N}.tmp");
        try
        {
            var content = JsonSerializer.SerializeToUtf8Bytes(entries.Values);
            if (content.Length > 1024 * 1024)
                throw new InvalidDataException("The plugin catalog exceeds its size limit.");
            File.WriteAllBytes(temp, content);
            File.Move(temp, catalogPath, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static Entry GetEntry(Dictionary<string, Entry> catalog, string pluginId) =>
        catalog.TryGetValue(pluginId, out var entry) ? entry : throw new InvalidOperationException("The MCP plugin is no longer installed.");

    private string NewStagingDirectory()
    {
        var parent = new DirectoryInfo(Path.Combine(root, "staging"));
        VerifyUnlinkedDirectories(parent);
        parent.Create();
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("Windows has no user identity for plugin staging.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[]
        {
            owner,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        })
        {
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        var staged = new DirectoryInfo(Path.Combine(parent.FullName, Guid.NewGuid().ToString("N")));
        staged.Create(security);
        return staged.FullName;
    }

    private static void VerifyUnlinkedDirectories(DirectoryInfo directory)
    {
        for (var current = directory; current is not null; current = current.Parent)
        {
            try
            {
                var attributes = File.GetAttributes(current.FullName);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("Plugin storage must use a regular local directory without filesystem links.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private string RevisionPath(string digest)
    {
        if (!IsDigest(digest))
            throw new InvalidDataException("The plugin revision identity is invalid.");
        return Path.Combine(root, "revisions", digest);
    }

    private void RemoveUnusedRevision(Dictionary<string, Entry> catalog, McpRevision? revision)
    {
        if (revision is null || catalog.Values.Any(entry =>
            entry.Current.Digest == revision.Digest || entry.Previous?.Digest == revision.Digest))
            return;
        DeleteDirectory(RevisionPath(revision.Digest));
    }

    private void DeleteDirectory(string directory)
    {
        var resolved = Path.GetFullPath(directory);
        if (!resolved.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The plugin directory is outside its storage root.");
        try
        {
            VerifyUnlinkedDirectories(new DirectoryInfo(resolved));
            if (Directory.Exists(resolved))
                Directory.Delete(resolved, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // An unused revision or staging directory is never launched.
        }
    }

    private async Task<T> UseStore<T>(Func<T> action, CancellationToken cancellationToken)
    {
        await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(action, cancellationToken).ConfigureAwait(false); }
        finally { operations.Release(); }
    }

    private static McpPlugin ToPlugin(Entry entry)
    {
        var launch = entry.Current.Launch;
        return new(entry.Id, launch.DisplayName, launch.Version, entry.Current.Digest, entry.Enabled, entry.Previous is not null,
            launch.IsBundle, launch.Executable, Array.AsReadOnly(launch.Arguments), launch.LoopbackEndpoint);
    }

    private sealed record Entry(string Id, McpRevision Current, McpRevision? Previous, bool Enabled);
}
