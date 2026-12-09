using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Arcanum.LocalServices;

internal static class McpDistributionInstaller
{
    private const long MaximumBytes = 256L * 1024 * 1024;
    private const int MaximumFiles = McpPluginFiles.CatalogFileLimit;
    private static readonly SemaphoreSlim RuntimeCacheGate = new(1, 1);

    internal static async Task<McpLaunch> PrepareAsync(McpOneClickEntry entry, McpCatalogRecipe recipe,
        string temporary, string destination, string runtimeCache, IProgress<int>? progress,
        CancellationToken token, HttpClient? client)
    {
        if (!Regex.IsMatch(entry.Id, @"\Acatalog-[a-z0-9][a-z0-9-]{0,79}\z"))
            throw new InvalidDataException("The catalog installation ID is invalid.");
        if (!CanInstall(entry))
            throw new InvalidOperationException("This release does not support this Windows processor.");

        var budget = new ExtractionBudget(token);
        string executable;
        string[] arguments;
        switch (recipe.Kind)
        {
            case "windows-zip":
            {
                var member = McpPluginFiles.RelativePath(recipe.Entrypoint);
                var archive = Path.Combine(temporary, "download.zip");
                await McpCatalogDownload.SaveAsync(entry, archive, progress, token, client).ConfigureAwait(false);
                using var zip = ZipFile.OpenRead(archive);
                var candidates = zip.Entries.Where(item =>
                    item.FullName.Replace('/', Path.DirectorySeparatorChar) == member).ToArray();
                if (candidates.Length != 1)
                    throw new InvalidDataException("The Windows release did not contain the expected executable.");
                executable = Path.GetFileName(member);
                CopyZipEntry(candidates[0], Path.Combine(destination, executable), budget);
                arguments = [];
                break;
            }
            case "node":
            case "python":
            {
                var runtime = recipe.Runtime ?? throw new InvalidDataException("The catalog does not specify a runtime.");
                var packages = recipe.Packages ?? [];
                if (packages.Length is 0 or > 192)
                    throw new InvalidDataException("Catalog recipes must specify between 1 and 192 dependency archives.");
                var python = recipe.Kind == "python";
                var cached = await GetRuntimeAsync(runtime, runtimeCache, temporary, token, client).ConfigureAwait(false);
                var downloads = new string[packages.Length];
                var completed = 0;
                await Parallel.ForEachAsync(Enumerable.Range(0, packages.Length),
                    new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 6 },
                    async (index, cancellation) =>
                    {
                        var package = packages[index];
                        var host = python ? "files.pythonhosted.org" : "registry.npmjs.org";
                        var extension = python ? ".whl" : ".tgz";
                        if (package.Url.Host != host || !package.Url.AbsolutePath.EndsWith(extension, StringComparison.Ordinal))
                            throw new InvalidDataException("A dependency does not match its package source.");
                        downloads[index] = Path.Combine(temporary, $"{index}{extension}");
                        await McpCatalogDownload.SavePinnedAsync(package, downloads[index], null, cancellation, client)
                            .ConfigureAwait(false);
                        progress?.Report(Interlocked.Increment(ref completed) * 95 / packages.Length);
                    }).ConfigureAwait(false);

                if (python)
                {
                    executable = Path.Combine("python", "python.exe");
                    PreparePython(cached, downloads, destination, budget);
                    var module = recipe.Entrypoint;
                    if (!Regex.IsMatch(module, @"\A[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*\z"))
                        throw new InvalidDataException("The Python entry module is invalid.");
                    arguments = ["-B", "-c",
                        "import os,runpy,site,sys;site.addsitedir(os.path.abspath('site-packages'));sys.argv=sys.argv[1:];runpy.run_module(sys.argv[0],run_name='__main__')",
                        module];
                }
                else
                {
                    executable = "node.exe";
                    using (var input = File.OpenRead(cached))
                        budget.Copy(input, Path.Combine(destination, executable), input.Length);
                    for (var index = 0; index < packages.Length; index++)
                    {
                        var target = McpPluginFiles.RelativePath(packages[index].Target ?? "");
                        if (!target.StartsWith("node_modules" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                            throw new InvalidDataException("The Node package destination is invalid.");
                        ExtractNodePackage(downloads[index], Path.Combine(destination, target), budget);
                    }
                    var script = McpPluginFiles.RelativePath(recipe.Entrypoint);
                    if (!script.EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                        !script.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) &&
                        !script.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase) ||
                        !File.Exists(Path.Combine(destination, script)))
                        throw new InvalidDataException("The Node package did not contain the expected entry script.");
                    arguments = NodeArguments(recipe, script);
                }

                break;
            }
            default:
                throw new InvalidDataException("This catalog recipe is unsupported.");
        }

        McpPluginFiles.ValidateExecutable(Path.Combine(destination, executable));
        return new(entry.Id, McpPluginFiles.BoundedText(entry.Name, "plugin name", 128),
            McpPluginFiles.BoundedText(entry.Version, "plugin version", 64), executable, arguments, false);
    }

    internal static string[] NodeArguments(McpCatalogRecipe recipe, string script)
    {
        // Catalog snapshots reject links. Resolve the files directly rather than
        // asking Node to inspect each ancestor of the staged directory.
        string[] flags = ["--preserve-symlinks", "--preserve-symlinks-main"];
        if (recipe.NodeExport is not { } export)
            return [.. flags, script];
        if (!Regex.IsMatch(export, @"\A[A-Za-z_$][A-Za-z0-9_$]*\z"))
            throw new InvalidDataException("The Node entry export is invalid.");

        const string loader = "import { resolve } from 'node:path'; " +
            "import { pathToFileURL } from 'node:url'; " +
            "const [script, entry] = process.argv.splice(1, 2); " +
            "const server = await import(pathToFileURL(resolve(script)).href); " +
            "await server[entry]([]);";
        return [.. flags, "--input-type=module", "-e", loader, "--", script, export];
    }

    internal static bool CanInstall(McpOneClickEntry entry) => entry.Recipe is null ||
        RuntimeInformation.OSArchitecture == Architecture.X64 && (!entry.Recipe.RequiresX64V3 || IsX64V3Supported());

    private static bool IsX64V3Supported() => X86Base.IsSupported && Avx2.IsSupported &&
        Bmi1.IsSupported && Bmi2.IsSupported && Fma.IsSupported && Lzcnt.IsSupported &&
        (X86Base.CpuId(1, 0).Ecx & ((1 << 22) | (1 << 29))) == ((1 << 22) | (1 << 29));

    private static async Task<string> GetRuntimeAsync(McpCatalogArtifact artifact, string cache, string temporary,
        CancellationToken token, HttpClient? client)
    {
        if (artifact.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit) ||
            artifact.Url.Host is not ("nodejs.org" or "www.python.org"))
            throw new InvalidDataException("The runtime package has an invalid source.");
        var cached = Path.Combine(cache, hash.ToLowerInvariant());
        await RuntimeCacheGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(cache);
            if (File.Exists(cached))
            {
                if ((File.GetAttributes(cached) & FileAttributes.ReparsePoint) != 0 || new FileInfo(cached).Length > MaximumBytes)
                    throw new InvalidDataException("The plugin runtime cache contains a filesystem link.");
                await using var stream = File.OpenRead(cached);
                var actual = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                if (Convert.ToHexString(actual).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    return cached;
            }
            var source = Path.Combine(temporary, "runtime-download");
            await McpCatalogDownload.SavePinnedAsync(artifact, source, null, token, client).ConfigureAwait(false);
            File.Move(source, cached, overwrite: true);
            return cached;
        }
        finally
        {
            RuntimeCacheGate.Release();
        }
    }

    private static void PreparePython(string archive, IEnumerable<string> wheels, string destination, ExtractionBudget budget)
    {
        var python = Path.Combine(destination, "python");
        foreach (var wheel in wheels)
        {
            using var z = ZipFile.OpenRead(wheel);
            foreach (var item in z.Entries.Where(item => item.Name.Length > 0))
            {
                var path = item.FullName.Split('/');
                if (path[0].EndsWith(".data", StringComparison.Ordinal))
                {
                    if (path.Length < 3)
                        throw new InvalidDataException("The Python package contains an invalid data path.");
                    if (path[1] == "scripts")
                        continue;
                    if (path[1] is not ("purelib" or "platlib"))
                        throw new InvalidDataException("The Python package needs an unsupported install location.");
                    path = path[2..];
                }
                var relative = McpPluginFiles.RelativePath(string.Join('/', path));
                CopyZipEntry(item, Path.Combine(destination, "site-packages", relative), budget);
            }
        }

        using var runtime = ZipFile.OpenRead(archive);
        foreach (var item in runtime.Entries.Where(item => item.Name.Length > 0))
        {
            var relative = McpPluginFiles.RelativePath(item.FullName);
            CopyZipEntry(item, Path.Combine(python, relative), budget);
        }
    }

    private static void ExtractNodePackage(string archive, string target, ExtractionBudget budget)
    {
        using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        // Registry packages usually use "package/". Some scoped type packages
        // use their unscoped package name as the archive's single directory.
        var namedPrefix = Path.GetFileName(target) + "/";
        string? prefix = null;
        while (tar.GetNextEntry() is { } item)
        {
            if (item.EntryType == TarEntryType.Directory)
                continue;
            prefix ??= item.Name.StartsWith("package/", StringComparison.Ordinal) ? "package/" : namedPrefix;
            if (item.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                !item.Name.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("The Node package contains an unsupported archive entry.");

            var relative = McpPluginFiles.RelativePath(item.Name[prefix.Length..]);
            budget.Copy(item.DataStream ?? Stream.Null, Path.Combine(target, relative), item.Length);
        }
    }

    private static void CopyZipEntry(ZipArchiveEntry entry, string destination, ExtractionBudget budget)
    {
        if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
            (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The plugin archive contains a filesystem link.");
        using var input = entry.Open();
        budget.Copy(input, destination, entry.Length);
    }

    private sealed class ExtractionBudget(CancellationToken token)
    {
        private long remaining = MaximumBytes;
        private int files;

        internal void Copy(Stream input, string destination, long expectedSize)
        {
            token.ThrowIfCancellationRequested();
            if (expectedSize < 0 || expectedSize > remaining || ++files > MaximumFiles)
                throw new InvalidDataException("The plugin exceeds the installed file or size limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (McpPluginFiles.CopyFile(input, destination, expectedSize) != expectedSize)
                throw new InvalidDataException("The plugin archive contains an invalid file size.");
            remaining -= expectedSize;
        }
    }
}
