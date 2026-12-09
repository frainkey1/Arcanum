using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Arcanum.LocalServices;

public static class ArcanumDataBackup
{
    private const string Database = "chats.sqlite3";
    private const string Manifest = "localchat-backup.json";
    private const string Prefix = "data/";
    private const string Format = "LocalChat.Data"; // Keep existing backup readers compatible.
    private const int Version = 1;
    private const int MaxManifestBytes = 64 * 1024 * 1024;

    public static bool HasPendingRestore(string data) => Directory.Exists(PendingPath(DataPath(data)));

    public static void Export(string data, string destination, CancellationToken token)
    {
        data = DataPath(data);
        destination = Path.GetFullPath(destination);
        if (IsBelow(data, destination) || IsBelow(PendingPath(data), destination))
            throw new IOException("Save the backup outside the Arcanum data folder.");

        RequireOrdinaryDirectory(data);
        using var maintenance = LockMaintenance(data);
        var snapshot = data + $".backup-db-{Guid.NewGuid():N}";
        var partial = destination + $".partial-{Guid.NewGuid():N}";
        try
        {
            token.ThrowIfCancellationRequested();
            SnapshotDatabase(Path.Combine(data, Database), snapshot);
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.Open(partial, ZipArchiveMode.Create))
            {
                AddFile(snapshot, Database);
                AddDirectory(data);
                var manifest = zip.CreateEntry(Manifest, CompressionLevel.Fastest);
                using var output = manifest.Open();
                var index = JsonSerializer.SerializeToUtf8Bytes(new BackupManifest(Format, Version, hashes));
                if (index.Length > MaxManifestBytes)
                    throw new InvalidDataException("This data folder contains too many file paths for a single backup.");
                output.Write(index);
                
                void AddDirectory(string directory)
                {
                    foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                            continue;
                        var relative = Path.GetRelativePath(data, item.FullName).Replace('\\', '/');
                        if (IsDatabaseWorkingFile(relative) ||
                            string.Equals(item.Name, Path.GetFileName(partial), StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (item is DirectoryInfo)
                        {
                            zip.CreateEntry(Prefix + relative + "/");
                            AddDirectory(item.FullName);
                        }
                        else
                        {
                            AddFile(item.FullName, relative);
                        }
                    }
                }

                void AddFile(string source, string relative)
                {
                    token.ThrowIfCancellationRequested();
                    using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var length = input.Length;
                    var modified = File.GetLastWriteTimeUtc(source);
                    var entry = zip.CreateEntry(Prefix + relative, CompressionLevel.Fastest);
                    using var output = entry.Open();
                    hashes.Add(relative, CopyAndHash(input, output, length, token));
                    if (File.GetLastWriteTimeUtc(source) != modified)
                        throw new IOException($"A file changed during backup. Finish the activity that is using '{Path.GetFileName(source)}' and try again.");
                }
            }

            token.ThrowIfCancellationRequested();
            File.Move(partial, destination, overwrite: true);
        }
        finally
        {
            TryDeleteFile(partial);
            TryDeleteFile(snapshot);
        }
    }

    public static void StageImport(string data, string source, CancellationToken token)
    {
        data = DataPath(data);
        var pending = PendingPath(data);
        if (Directory.Exists(pending))
            throw new IOException("A backup is already ready to restore. Reopen Arcanum to apply it.");
        var staging = data + $".restore-staging-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(staging);
            using (var zip = ZipFile.OpenRead(source))
            {
                var manifestEntry = zip.GetEntry(Manifest);
                if (manifestEntry is null || manifestEntry.Length > MaxManifestBytes)
                    throw new InvalidDataException("This file is not a Arcanum data backup.");
                BackupManifest? manifest;
                using (var input = manifestEntry.Open())
                    manifest = JsonSerializer.Deserialize<BackupManifest>(input);
                if (manifest is not { Format: Format, Version: Version, Files: not null })
                    throw new InvalidDataException("This Arcanum backup format is unsupported.");

                var remaining = new Dictionary<string, string>(manifest.Files, StringComparer.OrdinalIgnoreCase);
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var free = new DriveInfo(Path.GetPathRoot(staging)!).AvailableFreeSpace;
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if (ReferenceEquals(entry, manifestEntry))
                        continue;

                    var directory = entry.FullName.EndsWith('/');
                    var relative = ValidateEntry(entry, directory);
                    var target = Path.GetFullPath(Path.Combine(staging, relative));
                    if (!IsBelow(staging, target) || !paths.Add(target))
                        throw new InvalidDataException("The backup contains an unsafe or duplicate path.");
                    if (directory)
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    if (!remaining.Remove(relative, out var hash))
                        throw new InvalidDataException("A file is missing from the backup manifest.");
                    free -= entry.Length;
                    if (free < 0)
                        throw new IOException("There is insufficient space to unpack this backup.");

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using var input = entry.Open();
                    using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    if (!string.Equals(CopyAndHash(input, output, entry.Length, token), hash, StringComparison.Ordinal))
                        throw new InvalidDataException("A file in the backup failed its integrity check.");
                }

                if (remaining.Count != 0)
                    throw new InvalidDataException("The backup is missing one or more files.");
            }

            CheckDatabase(Path.Combine(staging, Database));
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, pending);
        }
        finally
        {
            // Only this operation's private staging folder can be removed.
            if (Directory.Exists(staging))
            {
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static string? ApplyPending(string data)
    {
        data = DataPath(data);
        var pending = PendingPath(data);
        if (!Directory.Exists(pending))
            return null;
        using var maintenance = LockMaintenance(data);
        RequireOrdinaryDirectory(pending);
        CheckDatabase(Path.Combine(pending, Database));

        string? previous = null;
        if (Directory.Exists(data))
        {
            RequireOrdinaryDirectory(data);
            previous = data + $".before-restore-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
            Directory.Move(data, previous);
        }

        try
        {
            Directory.Move(pending, data);
            // After an interruption between the two renames, the previous folder still exists.
            return previous ?? "";
        }
        catch
        {
            if (previous is not null && !Directory.Exists(data))
                Directory.Move(previous, data);
            throw;
        }
    }

    public static FileStream LockMaintenance(string data) =>
        File.Open(DataPath(data) + ".maintenance-lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    public static void CopyLegacyProfile(string source, string target)
    {
        source = DataPath(source);
        target = DataPath(target);
        if (Directory.Exists(target) || !File.Exists(Path.Combine(source, Database)))
            return;

        RequireOrdinaryDirectory(source);
        using var maintenance = LockMaintenance(source);
        var staging = target + $".migration-{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(staging);
            SnapshotDatabase(Path.Combine(source, Database), Path.Combine(staging, Database));
            CopyDirectory(source, staging);
            CheckDatabase(Path.Combine(staging, Database));
            new ModelLibrary(staging).MigrateDefaultFolder(Path.Combine(source, "Models"), Path.Combine(target, "models"));
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }

        void CopyDirectory(string from, string to)
        {
            foreach (var item in new DirectoryInfo(from).EnumerateFileSystemInfos())
            {
                if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    continue;
                if (string.Equals(from, source, StringComparison.OrdinalIgnoreCase) &&
                    (IsDatabaseWorkingFile(item.Name) || string.Equals(item.Name, "Models", StringComparison.OrdinalIgnoreCase)))
                    continue;
                var destination = Path.Combine(to, item.Name);
                if (item is DirectoryInfo)
                {
                    Directory.CreateDirectory(destination);
                    CopyDirectory(item.FullName, destination);
                }
                else
                {
                    File.Copy(item.FullName, destination);
                }
            }
        }
    }

    private static void SnapshotDatabase(string source, string destination)
    {
        using var from = OpenDatabase(source, SqliteOpenMode.ReadOnly);
        using var to = OpenDatabase(destination, SqliteOpenMode.ReadWriteCreate);
        from.BackupDatabase(to);
        using var journal = to.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode=DELETE;";
        journal.ExecuteScalar();
    }

    private static void CheckDatabase(string database)
    {
        if (!File.Exists(database))
            throw new InvalidDataException("The backup does not contain the Arcanum conversation database.");
        using var connection = OpenDatabase(database, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        if (command.ExecuteScalar() is not "ok")
            throw new InvalidDataException("The conversation database failed its integrity check.");
        command.CommandText = "PRAGMA user_version;";
        if (command.ExecuteScalar() is not long version || version is < 1 or > SqliteConversationStore.LatestSchemaVersion)
            throw new InvalidDataException("This conversation database is incompatible with this version of Arcanum.");
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('conversations','messages');";
        if (command.ExecuteScalar() is not 2L)
            throw new InvalidDataException("The backup does not contain a Arcanum conversation database.");
    }

    private static SqliteConnection OpenDatabase(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static string CopyAndHash(Stream input, Stream output, long expected, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        int read;
        while ((read = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            length += read;
            if (length > expected)
                throw new InvalidDataException("A backup file is larger than expected.");
            output.Write(buffer, 0, read);
            hash.AppendData(buffer, 0, read);
        }
        if (length != expected)
            throw new InvalidDataException("A backup file is incomplete or changed during transfer.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string ValidateEntry(ZipArchiveEntry entry, bool directory)
    {
        var name = entry.FullName;
        var type = (entry.ExternalAttributes >> 16) & 0xF000;
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || name.Contains('\\') ||
            type is not (0 or 0x8000 or 0x4000) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The backup contains an unsupported file entry.");
        var relative = name[Prefix.Length..];
        if (directory)
            relative = relative.TrimEnd('/');
        if (relative.Split('/').Any(InvalidPathPart) ||
            (IsDatabaseWorkingFile(relative) && !string.Equals(relative, Database, StringComparison.Ordinal)))
            throw new InvalidDataException("The backup contains an invalid file path.");
        return relative;
    }

    private static bool InvalidPathPart(string part)
    {
        if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return true;
        var device = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal)) &&
            "0123456789¹²³".Contains(device[^1]);
    }

    private static bool IsDatabaseWorkingFile(string relative) =>
        relative.Equals(Database, StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(Database + "-wal", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(Database + "-shm", StringComparison.OrdinalIgnoreCase) ||
        relative.Equals(Database + "-journal", StringComparison.OrdinalIgnoreCase);

    private static void RequireOrdinaryDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("Use a regular Arcanum data directory for backup and restore.");
    }

    private static string DataPath(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Path.GetDirectoryName(full) is not null ? full : throw new IOException("Choose an Arcanum data folder within a drive.");
    }

    private static bool IsBelow(string directory, string path) =>
        path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string PendingPath(string data) => data + ".restore-ready";

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed record BackupManifest(string Format, int Version, Dictionary<string, string> Files);
}
