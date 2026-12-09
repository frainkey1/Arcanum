using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arcanum.Desktop;

internal sealed record AppUpdatePackage(string Url, long Bytes, string Sha256);
internal sealed record StagedAppUpdate(int ParentId, long ParentStartTicks, string InstallDirectory, string DataDirectory,
    string RuntimeDirectory);

internal static class AppUpdateInstaller
{
    internal const string AssetName = "Arcanum-win-x64-app.zip";
    internal const string ApplyOption = "--apply-app-update";
    internal const string CleanupOption = "--cleanup-app-update";
    internal const string ErrorOption = "--app-update-error";
    internal const long MaximumDownloadBytes = 512L * 1024 * 1024;
    private const long MaximumExtractedBytes = 1024L * 1024 * 1024;
    private const string Executable = "Arcanum.exe";
    private const string AppDirectoryPrefix = "app/";
    private const string AppAssembly = "Arcanum.dll";
    private const string UpdateFolder = "app-updates";
    private static readonly Regex LanguageDirectory = new(@"^[a-z]{2,3}(?:-[a-zA-Z]{2,4})?$",
        RegexOptions.CultureInvariant);
    private static readonly HashSet<string> RequiredFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        AppAssembly, "Arcanum.deps.json", "Arcanum.runtimeconfig.json", "hostfxr.dll", "hostpolicy.dll"
    };

    internal static async Task<string> StageAsync(HttpClient client, AppUpdatePackage package, string tag, string dataDirectory,
        IProgress<double> progress, CancellationToken token)
    {
        var stage = Path.Combine(dataDirectory, UpdateFolder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var zip = Path.Combine(stage, AssetName);
            await DownloadAsync(client, package, zip, progress, token);
            var payload = Path.Combine(stage, "payload");
            var assembly = await Task.Run(() => Extract(zip, payload, token), token);
            var version = FileVersionInfo.GetVersionInfo(Path.Combine(payload, assembly)).ProductVersion?.Split('+', 2)[0];
            if (version is null || MainWindow.CompareAppRelease(tag, version) != 0)
                throw new InvalidDataException("The update ZIP’s app version does not match the GitHub release tag.");
            File.Delete(zip);
            return stage;
        }
        catch
        {
            TryDelete(stage);
            throw;
        }
    }

    private static async Task DownloadAsync(HttpClient client, AppUpdatePackage package, string zip,
        IProgress<double> progress, CancellationToken token)
    {
        using var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } size && size != package.Bytes)
            throw new IOException("GitHub returned an unexpected download size.");

        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var file = File.Create(zip);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long written = 0;
        var lastPercent = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token)) != 0)
        {
            written += count;
            if (written > package.Bytes)
                throw new IOException("The download exceeded the size listed on GitHub.");
            await file.WriteAsync(buffer.AsMemory(0, count), token);
            hash.AppendData(buffer, 0, count);
            var percent = (int)(100 * written / package.Bytes);
            if (percent != lastPercent)
            {
                progress.Report(percent);
                lastPercent = percent;
            }
        }
        if (written != package.Bytes ||
            !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The update ZIP did not match the SHA-256 digest and size listed on GitHub.");
    }

    internal static string Extract(string zip, string payload, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count > 3000)
            throw new InvalidDataException("The update ZIP contains too many files.");

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Name.Length == 0)
                continue;
            var path = entry.FullName.Replace('\\', '/');
            if (!IsAppFile(path) || !files.Add(path) || entry.Length > MaximumExtractedBytes - bytes)
                throw new InvalidDataException("The update ZIP contains an unexpected file or exceeds its size limit.");
            bytes += entry.Length;
            var destination = Path.Combine(payload, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination);
        }
        return ValidateAppLayout(files);
    }

    private static bool IsAppFile(string path)
    {
        var parts = path.Split('/');
        if (parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return false;
        if (path.Equals(Executable, StringComparison.OrdinalIgnoreCase) || IsLicenseFile(path))
            return true;

        var relative = path.StartsWith(AppDirectoryPrefix, StringComparison.OrdinalIgnoreCase)
            ? path[AppDirectoryPrefix.Length..] : path;
        parts = relative.Split('/');
        if (parts.Length == 1)
        {
            var extension = Path.GetExtension(relative).ToLowerInvariant();
            return extension is ".dll" or ".pdb" or ".txt" or ".xml" ||
                RequiredFiles.Contains(relative) || relative.Equals("createdump.exe", StringComparison.OrdinalIgnoreCase);
        }
        return parts[0] is "Assets" or "runtimes" ||
            (parts.Length == 2 && LanguageDirectory.IsMatch(parts[0]) &&
                relative.EndsWith(".resources.dll", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLicenseFile(string path) => path.StartsWith("licenses/", StringComparison.OrdinalIgnoreCase);

    private static string ValidateAppLayout(HashSet<string> files)
    {
        var grouped = files.Any(path => path.StartsWith(AppDirectoryPrefix, StringComparison.OrdinalIgnoreCase));
        var prefix = grouped ? AppDirectoryPrefix : "";
        if (!files.Contains(Executable) || RequiredFiles.Any(name => !files.Contains(prefix + name)) ||
            (grouped && files.Any(path => !path.Equals(Executable, StringComparison.OrdinalIgnoreCase) &&
                !IsLicenseFile(path) && !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("The update ZIP does not contain a complete Windows app.");
        return prefix + AppAssembly;
    }

    internal static void Start(string stage, StagedAppUpdate plan)
    {
        var executable = Path.Combine(stage, "payload", Executable);
        var planFile = Path.Combine(stage, "install.json");
        File.WriteAllText(planFile, JsonSerializer.Serialize(plan));
        using var process = Launch(executable, ApplyOption, planFile);
    }

    internal static int ApplyAndRestart(string planFile)
    {
        StagedAppUpdate? plan = null;
        var stage = Path.GetDirectoryName(Path.GetFullPath(planFile))!;
        string? error = null;
        var preserveStage = false;
        var executable = "";
        try
        {
            plan = JsonSerializer.Deserialize<StagedAppUpdate>(File.ReadAllText(planFile))
                ?? throw new InvalidDataException("The app update plan is missing.");
            if (!IsStage(plan.DataDirectory, stage))
                throw new InvalidDataException("The update folder could not be verified.");
            executable = Path.Combine(plan.InstallDirectory, Executable);
            WaitForOriginalApp(plan);
            using var updateLock = new Mutex(false, "Local\\ArcanumUpdate-" +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.InstallDirectory.ToUpperInvariant()))));
            try
            {
                if (!updateLock.WaitOne(0))
                    throw new IOException("Another Arcanum update is already running.");
            }
            catch (AbandonedMutexException) { }
            try
            {
                ReplaceAppFiles(Path.Combine(stage, "payload"), plan.InstallDirectory);
            }
            finally
            {
                updateLock.ReleaseMutex();
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or
            InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            error = $"Arcanum could not install the update. {failure.Message}";
            preserveStage = failure is UpdateRollbackException;
        }

        if (plan is null || executable.Length == 0)
            return 1;

        try
        {
            var arguments = new List<string> { "--data-dir", plan.DataDirectory, "--runtime-dir", plan.RuntimeDirectory };
            if (!preserveStage)
                arguments.AddRange([CleanupOption, stage]);
            if (error is not null)
                arguments.AddRange([ErrorOption, error]);
            using var restarted = Launch(executable, arguments.ToArray());
        }
        catch (Exception failure) when (failure is IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception)
        {
            return 1;
        }
        return error is null ? 0 : 1;
    }

    private static void WaitForOriginalApp(StagedAppUpdate plan)
    {
        Process parent;
        try { parent = Process.GetProcessById(plan.ParentId); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            if (!parent.HasExited && parent.StartTime.ToUniversalTime().Ticks == plan.ParentStartTicks &&
                !parent.WaitForExit(120_000))
                throw new IOException("Arcanum did not close in time. Open Support and try again.");
        }
    }

    internal static void ReplaceAppFiles(string payload, string installation)
    {
        if (!File.Exists(Path.Combine(installation, Executable)))
            throw new IOException("This folder does not contain an Arcanum installation.");
        RejectReparsePoint(installation);

        var files = Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories).Select(source =>
            (Source: source, Relative: Path.GetRelativePath(payload, source).Replace('\\', '/'))).ToArray();
        if (files.Any(file => !IsAppFile(file.Relative)))
            throw new InvalidDataException("The staged application files are incomplete.");
        var assembly = ValidateAppLayout(files.Select(file => file.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase));
        if (assembly == AppAssembly && File.Exists(Path.Combine(installation, AppDirectoryPrefix, AppAssembly)))
            throw new InvalidDataException("This update ZIP uses the older installation layout.");

        var transaction = Path.Combine(installation, ".arcanum-update-" + Guid.NewGuid().ToString("N"));
        var applied = new Stack<(string Destination, string? Backup)>();
        Directory.CreateDirectory(transaction);
        var keepBackup = false;
        try
        {
            foreach (var (source, relative) in files.OrderBy(file =>
                file.Relative.Equals(Executable, StringComparison.OrdinalIgnoreCase)))
            {
                var destination = Path.Combine(installation, relative);
                var folder = ResolveDestinationFolder(installation, relative);
                Directory.CreateDirectory(folder);
                if (File.Exists(destination))
                    RejectReparsePoint(destination);
                var prepared = Path.Combine(transaction, "replacement");
                File.Copy(source, prepared);
                if (File.Exists(destination))
                {
                    var backup = Path.Combine(transaction, applied.Count.ToString());
                    File.Replace(prepared, destination, backup, ignoreMetadataErrors: true);
                    applied.Push((destination, backup));
                }
                else
                {
                    File.Move(prepared, destination);
                    applied.Push((destination, null));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                foreach (var (destination, backup) in applied)
                {
                    if (backup is null)
                        File.Delete(destination);
                    else
                        File.Move(backup, destination, overwrite: true);
                }
            }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            {
                keepBackup = true;
                throw new UpdateRollbackException($"Previous app files are available in {transaction}.", rollback);
            }
            throw;
        }
        finally
        {
            if (!keepBackup)
                TryDelete(transaction);
        }

        static string ResolveDestinationFolder(string root, string relative)
        {
            var parts = relative.Split('/');
            var directory = root;
            foreach (var part in parts.SkipLast(1))
            {
                directory = Path.Combine(directory, part);
                if (Directory.Exists(directory))
                    RejectReparsePoint(directory);
            }
            return directory;
        }
    }

    private static void RejectReparsePoint(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Arcanum cannot update through a linked app folder or file.");
    }

    private static Process Launch(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Windows could not start Arcanum.");
    }

    internal static async Task CleanupAsync(string dataDirectory, string stage)
    {
        if (!IsStage(dataDirectory, stage))
            return;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            if (TryDelete(stage))
                return;
            await Task.Delay(500);
        }
    }

    private static bool IsStage(string dataDirectory, string stage) =>
        Guid.TryParseExact(Path.GetFileName(stage), "N", out _) &&
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(stage)),
            Path.GetFullPath(Path.Combine(dataDirectory, UpdateFolder)), StringComparison.OrdinalIgnoreCase);

    private static bool TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class UpdateRollbackException(string message, Exception inner) : IOException(message, inner);
}
