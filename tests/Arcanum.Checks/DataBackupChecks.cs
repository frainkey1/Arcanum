using System.IO;
using System.IO.Compression;
using Arcanum.LocalServices;

internal static class DataBackupChecks
{
    public static void Run(string scratch)
    {
        var root = Directory.CreateDirectory(Path.Combine(scratch, Guid.NewGuid().ToString("N"))).FullName;
        var data = Path.Combine(root, "app-data");
        var store = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3"));
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(data, "chats.sqlite3")};Pooling=False");
        connection.Open();
        var first = store.CreateConversation().Id;
        var project = Directory.CreateDirectory(Path.Combine(data, "ProjectFiles", "project")).FullName;
        File.WriteAllText(Path.Combine(project, "notes.txt"), "Project notes");
        Directory.CreateDirectory(Path.Combine(project, "empty"));
        File.WriteAllText(Path.Combine(data, "preferences.json"), "{\"ProfileName\":\"Original\"}");

        var archive = Path.Combine(root, "export.localchat.zip");
        ArcanumDataBackup.Export(data, archive, CancellationToken.None);
        var newer = store.CreateConversation().Id;
        connection.Close();
        File.WriteAllText(Path.Combine(data, "preferences.json"), "{\"ProfileName\":\"Newer\"}");

        var unsafeArchive = Path.Combine(root, "unsafe.localchat.zip");
        File.Copy(archive, unsafeArchive);
        using (var zip = ZipFile.Open(unsafeArchive, ZipArchiveMode.Update))
            WriteEntry(zip, "data/../outside.txt", "Not extracted");
        Reject(unsafeArchive);

        var damagedArchive = Path.Combine(root, "damaged.localchat.zip");
        File.Copy(archive, damagedArchive);
        using (var zip = ZipFile.Open(damagedArchive, ZipArchiveMode.Update))
        {
            zip.GetEntry("data/ProjectFiles/project/notes.txt")!.Delete();
            WriteEntry(zip, "data/ProjectFiles/project/notes.txt", "Broken");
        }
        Reject(damagedArchive);

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            var canceledArchive = Path.Combine(root, "canceled.localchat.zip");
            try { ArcanumDataBackup.Export(data, canceledArchive, canceled.Token); }
            catch (OperationCanceledException) when (!File.Exists(canceledArchive)) { }
            if (File.Exists(canceledArchive))
                throw new InvalidOperationException("Canceled export left a backup file.");
        }

        ArcanumDataBackup.StageImport(data, archive, CancellationToken.None);
        if (!ArcanumDataBackup.HasPendingRestore(data) || store.ListConversations().Count != 2)
            throw new InvalidOperationException("Staging a backup should preserve the live profile.");
        var previous = ArcanumDataBackup.ApplyPending(data);
        if (string.IsNullOrEmpty(previous) || !Directory.Exists(previous) || ArcanumDataBackup.HasPendingRestore(data))
            throw new InvalidOperationException("Restore should keep the previous data and consume the staged backup.");

        var restored = new SqliteConversationStore(Path.Combine(data, "chats.sqlite3")).ListConversations();
        var saved = new SqliteConversationStore(Path.Combine(previous, "chats.sqlite3")).ListConversations();
        if (restored is not [{ Id: var restoredId }] || restoredId != first || !saved.Any(chat => chat.Id == newer) ||
            File.ReadAllText(Path.Combine(data, "preferences.json")) != "{\"ProfileName\":\"Original\"}" ||
            File.ReadAllText(Path.Combine(project, "notes.txt")) != "Project notes" ||
            !Directory.Exists(Path.Combine(project, "empty")))
            throw new InvalidOperationException("Restore should recover the original chat database, preferences, and project files.");
        var oldModels = Directory.CreateDirectory(Path.Combine(data, "Models")).FullName;
        var model = Path.Combine(oldModels, "fixture.gguf");
        File.WriteAllText(model, "Model fixture");
        new ModelLibrary(data).ChangeManagedFolder(oldModels);
        var migrated = Path.Combine(root, ".arcanum");
        ArcanumDataBackup.CopyLegacyProfile(data, migrated);
        var library = new ModelLibrary(migrated);
        if (library.ManagedFolder != Path.Combine(migrated, "models") || !library.Roots.Contains(oldModels) ||
            !File.Exists(model) || File.Exists(Path.Combine(migrated, "models", "fixture.gguf")) ||
            new SqliteConversationStore(Path.Combine(migrated, "chats.sqlite3")).ListConversations().Single().Id != first ||
            File.ReadAllText(Path.Combine(migrated, "ProjectFiles", "project", "notes.txt")) != "Project notes")
            throw new InvalidOperationException("Migration should copy the profile and keep old models linked.");

        File.WriteAllText(Path.Combine(migrated, "preferences.json"), "Current Arcanum preferences");
        ArcanumDataBackup.CopyLegacyProfile(data, migrated);
        if (File.ReadAllText(Path.Combine(migrated, "preferences.json")) != "Current Arcanum preferences")
            throw new InvalidOperationException("Migration should preserve an existing Arcanum profile.");

        Console.WriteLine("Backup compatibility, integrity, and the Arcanum profile migration passed.");

        void Reject(string path)
        {
            try { ArcanumDataBackup.StageImport(data, path, CancellationToken.None); }
            catch (InvalidDataException) when (!ArcanumDataBackup.HasPendingRestore(data) &&
                                               !File.Exists(Path.Combine(root, "outside.txt"))) { return; }
            throw new InvalidOperationException("A damaged or unsafe archive was accepted.");
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(content);
    }
}
