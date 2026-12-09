using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Arcanum.ToolHost;
using Microsoft.Win32.SafeHandles;

namespace Arcanum.LocalServices;

/// <summary>Bounds the workspace's built-in file operations to the selected local folder.</summary>
public sealed class TeamFolderTools
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxListedFiles = 200;
    private const int MaxScannedEntries = 4000;
    private const int MaxOutputChars = 6000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> OmittedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "dist", "out", ".next", "__pycache__",
        ".venv", "venv", "coverage", ".cache", "target"
    };
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };
    private static readonly char[] DirectorySeparators = ['\\', '/'];
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars();

    public TeamFolderTools(string root)
    {
        Root = ValidateLocalPath(root);
        using var directories = LockDirectories(Root);
    }

    public string Root { get; }

    public (TeamFolderTools Folder, string RelativePath) FileTarget(string target, bool fullAccess)
    {
        if (!fullAccess)
            return (this, target);

        var path = Path.GetFullPath(target, Root);
        var drive = Path.GetPathRoot(path) ?? throw new ArgumentException("Choose a file on a local drive.", nameof(target));
        return (new TeamFolderTools(drive), Path.GetRelativePath(drive, path));
    }

    public string ListFiles()
    {
        using var directories = LockDirectories(Root);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var pending = new Queue<string>();
        var output = new StringBuilder();
        var scanned = 0;
        var listed = 0;
        pending.Enqueue(Root);
        while (pending.TryDequeue(out var directory))
        {
            if (!directory.Equals(Root, StringComparison.OrdinalIgnoreCase))
            {
                try { directories.Hold(directory, directory: true); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
            }

            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
            {
                if (++scanned > MaxScannedEntries || listed >= MaxListedFiles || output.Length >= 18_000)
                    return output.AppendLine("… File listing truncated.").ToString();

                if (item is DirectoryInfo)
                {
                    if (!OmittedDirectories.Contains(item.Name))
                        pending.Enqueue(item.FullName);
                }
                else if (!item.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                {
                    output.AppendLine(Path.GetRelativePath(Root, item.FullName));
                    listed++;
                }
            }
        }

        return listed == 0 ? "No project files yet." : output.ToString();
    }

    public async Task<string> ReadAsync(string relativePath, CancellationToken token) =>
        (await ReadTextAsync(relativePath, token).ConfigureAwait(false)).Text;

    private async Task<(string Text, Encoding Encoding, bool HasPreamble)> ReadTextAsync(string relativePath, CancellationToken token)
    {
        var file = ResolveFile(relativePath);
        using var directories = LockDirectories(Path.GetDirectoryName(file)!);
        using var handle = OpenPath(file, directory: false);
        var info = Inspect(handle, file);
        if (info.LinkCount != 1)
            throw new IOException("Files with hard links cannot be read through the project file tool.");

        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length > MaxFileBytes)
            throw new IOException($"Project file reads are limited to {MaxFileBytes / 1024} KiB.");
        token.ThrowIfCancellationRequested();
        var bytes = new byte[MaxFileBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: token)
            .ConfigureAwait(false);
        if (count > MaxFileBytes)
            throw new IOException($"Project file reads are limited to {MaxFileBytes / 1024} KiB.");
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes, 0, count), Utf8, detectEncodingFromByteOrderMarks: true);
            var text = reader.ReadToEnd();
            if (text.Contains('\0'))
                throw new IOException("The selected file is not a readable text file.");
            var encoding = reader.CurrentEncoding;
            var preamble = encoding.GetPreamble();
            return (text, encoding, preamble.Length > 0 && bytes.AsSpan(0, count).StartsWith(preamble));
        }
        catch (DecoderFallbackException ex)
        {
            throw new IOException("The selected file is not a supported text file.", ex);
        }
    }

    public static string TextRevision(string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Utf8.GetBytes(text)));

    public async Task<string> ReplaceAsync(string relativePath, string oldText, string replacement, CancellationToken token,
        string? expectedRevision = null)
    {
        if (oldText.Length == 0)
            throw new ArgumentException("Supply the exact existing text to replace.", nameof(oldText));
        var (contents, encoding, hasPreamble) = await ReadTextAsync(relativePath, token).ConfigureAwait(false);
        if (expectedRevision is not null && TextRevision(contents) != expectedRevision)
            throw new IOException("The file changed after review. Create a new edit proposal.");
        if (contents.Contains("\r\n", StringComparison.Ordinal))
        {
            oldText = oldText.Replace("\r\n", "\n").Replace("\n", "\r\n");
            replacement = replacement.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
        var position = contents.IndexOf(oldText, StringComparison.Ordinal);
        if (position < 0 || contents.IndexOf(oldText, position + 1, StringComparison.Ordinal) >= 0)
            throw new IOException("The original text must occur exactly once in the file. Read the current file and retry.");
        var updated = string.Concat(contents.AsSpan(0, position), replacement, contents.AsSpan(position + oldText.Length));
        return await WriteTextAsync(relativePath, updated, encoding, hasPreamble, token, createOnly: false, contents).ConfigureAwait(false);
    }

    public Task<string> WriteAsync(string relativePath, string contents, CancellationToken token, bool createOnly = false) =>
        WriteTextAsync(relativePath, contents, Utf8, hasPreamble: false, token, createOnly, expectedContents: null);

    private async Task<string> WriteTextAsync(string relativePath, string contents, Encoding encoding,
        bool hasPreamble, CancellationToken token, bool createOnly, string? expectedContents)
    {
        var file = ResolveFile(relativePath);
        var preamble = hasPreamble ? encoding.GetPreamble() : [];
        var byteCount = encoding.GetByteCount(contents) + preamble.Length;
        if (contents.Contains('\0') || byteCount > MaxFileBytes)
            throw new IOException($"Project file writes accept up to {MaxFileBytes / 1024} KiB of text.");

        token.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(file)!;
        using var directories = LockDirectories(Root);
        if (!directory.Equals(Root, StringComparison.OrdinalIgnoreCase))
            foreach (var segment in Path.GetRelativePath(Root, directory).Split(DirectorySeparators))
            {
                token.ThrowIfCancellationRequested();
                var next = Path.Combine(directories.Last, segment);
                Directory.CreateDirectory(next);
                directories.Hold(next, directory: true);
            }

        if (TryGetAttributes(file) is not null)
        {
            using var handle = OpenPath(file, directory: false);
            if (Inspect(handle, file).LinkCount != 1)
                throw new IOException("Files with hard links cannot be replaced through the project file tool.");
        }

        var temporary = Path.Combine(directory, $".arcanum-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true))
            {
                if (preamble.Length > 0)
                    await stream.WriteAsync(preamble, token).ConfigureAwait(false);
                await stream.WriteAsync(encoding.GetBytes(contents), token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }

            if (expectedContents is not null &&
                await ReadAsync(relativePath, token).ConfigureAwait(false) != expectedContents)
                throw new IOException("The file changed during the edit. Read the latest contents and retry.");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, file, overwrite: !createOnly);
            return $"Wrote {Path.GetRelativePath(Root, file)} ({byteCount:N0} bytes).";
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public async Task<string> RunAsync(string executable, IReadOnlyList<string> args, CancellationToken token)
    {
        using var directories = LockDirectories(Root);
        var result = await RunProcessAsync(ResolveExecutable(executable), args, Root, token).ConfigureAwait(false);
        return $"Exit code {result.ExitCode}{Environment.NewLine}{result.Output}".TrimEnd();
    }

    public async Task<string> ReadGitChangesAsync(bool diff, CancellationToken token)
    {
        using var directories = LockDirectories(Root);
        var git = ResolveExecutable("git");
        var root = await RunProcessAsync(git, ["rev-parse", "--show-toplevel"], Root, token, cleanGitEnvironment: true)
            .ConfigureAwait(false);
        if (root.ExitCode != 0 || !ValidateLocalPath(root.Output).Equals(Root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select the repository root as the project folder to review Git changes.");
        var config = await RunProcessAsync(git, ["config", "--get-regexp", "^filter\\."], Root, token, cleanGitEnvironment: true)
            .ConfigureAwait(false);
        if (config.ExitCode != 1)
            throw new InvalidOperationException("This repository has file filters or could not be checked for them.");
        string[] flags = ["--no-optional-locks", "--no-pager", "-c", "core.fsmonitor=false"];
        string[] arguments = diff
            ? ["diff", "--no-ext-diff", "--no-textconv", "--ignore-submodules=all", "--", "."]
            : ["status", "--short", "--ignore-submodules=all", "--", "."];
        var result = await RunProcessAsync(git, [..flags, ..arguments], Root, token, cleanGitEnvironment: true)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new IOException($"Git exited with code {result.ExitCode}. {result.Output}");
        return string.IsNullOrWhiteSpace(result.Output) ? "No changes." : result.Output;
    }

    public static async Task<string> CreateWorktreeAsync(string source, string destination, CancellationToken token)
    {
        var from = ValidateLocalPath(source);
        var to = ValidateLocalPath(destination);
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a separate folder for the Git worktree.", nameof(destination));
        using var sourceDirectories = LockDirectories(from);
        var parent = Path.GetDirectoryName(to) ??
            throw new ArgumentException("Choose a folder below the drive root for the worktree.", nameof(destination));
        using var destinationDirectories = LockDirectories(parent);
        if (TryGetAttributes(to) is { } attributes)
        {
            if (!attributes.HasFlag(FileAttributes.Directory))
                throw new IOException("The Git worktree destination is a file.");
            destinationDirectories.Hold(to, directory: true);
            if (Directory.EnumerateFileSystemEntries(to).Any())
                throw new IOException("Choose an empty or new folder for the Git worktree.");
        }

        var git = ResolveExecutable("git");
        var check = await RunProcessAsync(git, ["rev-parse", "--show-toplevel"], from, token, cleanGitEnvironment: true)
            .ConfigureAwait(false);
        if (check.ExitCode != 0 || !ValidateLocalPath(check.Output).Equals(from, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Select the root folder of a Git working tree.");

        var create = await RunProcessAsync(git,
            ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "-c", "submodule.recurse=false",
                "worktree", "add", "--detach", "--", to, "HEAD"],
            from, token, cleanGitEnvironment: true).ConfigureAwait(false);
        if (create.ExitCode != 0)
            throw new IOException($"Git could not create the worktree (exit {create.ExitCode}). {create.Output}");
        using var verified = LockDirectories(to);
        return to;
    }

    private string ResolveFile(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new ArgumentException("Use a path relative to the project folder.", nameof(relativePath));

        foreach (var segment in relativePath.Split(DirectorySeparators))
            if (!ValidName(segment) || segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The project path contains an invalid or reserved name.", nameof(relativePath));

        var path = Path.GetFullPath(relativePath, Root);
        if (!path.StartsWith(Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The file must be inside the project folder.", nameof(relativePath));
        return path;
    }

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= 255 && !name.EndsWith('.') && !name.EndsWith(' ') &&
        name.IndexOfAny(InvalidNameCharacters) < 0 &&
        !DeviceNames.Contains(name.Split('.')[0].TrimEnd());

    private static FileAttributes? TryGetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static string ValidateLocalPath(string path)
    {
        var drive = Path.GetPathRoot(path);
        if (!Path.IsPathFullyQualified(path) || drive is not { Length: 3 } || drive[1] != ':' ||
            path[drive.Length..].Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => !ValidName(segment)))
            throw new ArgumentException("Choose a fully qualified folder or executable on a local drive.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string ResolveExecutable(string executable)
    {
        if (Path.IsPathFullyQualified(executable))
        {
            var path = ValidateLocalPath(executable);
            return Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                ? path
                : throw new FileNotFoundException("Choose an existing Windows .exe to run.", executable);
        }

        if (!ValidName(executable) || (Path.HasExtension(executable) &&
            !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Use a Windows executable name or a fully qualified .exe path.", nameof(executable));
        var name = Path.HasExtension(executable) ? executable : executable + ".exe";
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 })
                continue;
            var candidate = Path.Combine(path, name);
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException("The approved executable was not found on PATH.", executable);
    }

    private static async Task<(int ExitCode, string Output)> RunProcessAsync(
        string executable, IReadOnlyList<string> args, string directory, CancellationToken token, bool cleanGitEnvironment = false)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        if (cleanGitEnvironment)
        {
            start.StandardOutputEncoding = Encoding.UTF8;
            start.StandardErrorEncoding = Encoding.UTF8;
            foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        }

        using var job = new WindowsJob();
        using var process = Process.Start(start) ?? throw new IOException("Windows could not start the approved executable.");
        try
        {
            try { job.Own(process); }
            catch (Win32Exception) when (process.HasExited) { }
            process.StandardInput.Close();
            var stdout = ReadTailAsync(process.StandardOutput, deadline.Token);
            var stderr = ReadTailAsync(process.StandardError, deadline.Token);
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), stdout, stderr).ConfigureAwait(false);
            var combined = string.Join(Environment.NewLine,
                new[] { await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false) }.Where(line => line.Length > 0));
            return (process.ExitCode, combined);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The approved command exceeded three minutes.");
        }
        finally
        {
            job.Dispose();
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ReadTailAsync(StreamReader reader, CancellationToken token)
    {
        var tail = new StringBuilder();
        var buffer = new char[1024];
        for (int read; (read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0;)
        {
            tail.Append(buffer, 0, read);
            if (tail.Length > MaxOutputChars)
                tail.Remove(0, tail.Length - MaxOutputChars);
        }
        return tail.ToString().Trim();
    }

    private static DirectoryLocks LockDirectories(string path)
    {
        var locks = new DirectoryLocks();
        try
        {
            var root = Path.GetPathRoot(path)!;
            locks.Hold(root, directory: true);
            foreach (var segment in path[root.Length..].Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries))
                locks.Hold(Path.Combine(locks.Last, segment), directory: true);
            return locks;
        }
        catch
        {
            locks.Dispose();
            throw;
        }
    }

    private sealed class DirectoryLocks : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        internal string Last { get; private set; } = "";

        internal void Hold(string path, bool directory)
        {
            var handle = OpenPath(path, directory);
            handles.Add(handle);
            Last = path;
        }

        public void Dispose()
        {
            for (var index = handles.Count - 1; index >= 0; index--)
                handles[index].Dispose();
        }
    }

    // No delete-sharing keeps an inspected parent from being renamed or replaced during a file operation.
    // OPEN_REPARSE_POINT inspects the actual link rather than opening its destination.
    private static SafeFileHandle OpenPath(string path, bool directory)
    {
        const uint readAttributes = 0x80;
        const uint genericRead = 0x80000000;
        const uint shareReadWrite = 3;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x200000;
        const uint backupSemantics = 0x2000000;

        var handle = CreateFile(path, directory ? readAttributes : genericRead, shareReadWrite, IntPtr.Zero,
            openExisting, openReparsePoint | backupSemantics, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw new IOException($"Could not open {path}.", new Win32Exception(Marshal.GetLastWin32Error()));
            var attributes = (FileAttributes)Inspect(handle, path).Attributes;
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new IOException("Linked paths and paths of the wrong type cannot be accessed through the project file tool.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static FileInformation Inspect(SafeFileHandle handle, string path) =>
        GetFileInformationByHandle(handle, out var info)
            ? info : throw new IOException($"Could not inspect {path}.", new Win32Exception(Marshal.GetLastWin32Error()));

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string filename, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created;
        public System.Runtime.InteropServices.ComTypes.FILETIME Accessed;
        public System.Runtime.InteropServices.ComTypes.FILETIME Written;
        public uint VolumeSerial;
        public uint SizeHigh;
        public uint SizeLow;
        public uint LinkCount;
        public uint IndexHigh;
        public uint IndexLow;
    }
}

