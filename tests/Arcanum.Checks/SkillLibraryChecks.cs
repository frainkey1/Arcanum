using System.IO;
using System.IO.Compression;
using Arcanum.LocalServices;

internal static class SkillLibraryChecks
{
    internal static void Run(string scratch)
    {
        var directory = Path.Combine(scratch, $"skills-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var libraryPath = Path.Combine(directory, "Library");
        var library = new SkillLibrary(libraryPath);
        var bundled = library.GetSkills();
        Require(bundled.Count == 28 && bundled.All(skill => skill.IsEnabled) &&
            bundled.All(skill => skill.Id is not ("reflection" or "critical-thinking-and-logical-reasoning")),
            "Install the shared starters and bundled skills without the two personal skills.");
        library.Remove("document-review");
        library.Remove("brainstorming");
        Require(new SkillLibrary(libraryPath).GetSkills().Count == bundled.Count - 2,
            "Keep removed starter and bundled skills removed after restart.");

        var package = Path.Combine(directory, "Package");
        var references = Directory.CreateDirectory(Path.Combine(package, "references"));
        var scripts = Directory.CreateDirectory(Path.Combine(package, "scripts"));
        var markdown = """
            ---
            name: Fixture skill
            description: Transfer a local skill package.
            metadata:
              version: '2.0.0'
            ---

            Follow the guide for the fixture.
            """;
        var existingPath = Path.Combine(directory, "Existing");
        var existing = new SkillLibrary(existingPath, includeStarterSkills: false);
        var edited = existing.Save(null, markdown.Replace("Fixture skill", "Brainstorming", StringComparison.Ordinal));
        existing.SetEnabled(edited.Id, false);
        File.WriteAllText(Path.Combine(existingPath, ".starters-installed"), "");
        var upgraded = new SkillLibrary(existingPath);
        Require(upgraded.GetSkills().Count == 26 && upgraded.ResolveEnabled("brainstorming") is null &&
            upgraded.ReadMarkdown("brainstorming").Contains("Follow the guide for the fixture.", StringComparison.Ordinal),
            "Install the new bundle on upgrade and preserve the edited skill and its disabled state.");

        File.WriteAllText(Path.Combine(package, "SKILL.md"), markdown);
        File.WriteAllText(Path.Combine(references.FullName, "guide.md"), "This is the bundled guide.");
        File.WriteAllText(Path.Combine(scripts.FullName, "helper.ps1"), "Script fixture stays out of chat context.");

        var skill = library.ImportFolder(package);
        Require(!skill.IsEnabled && library.ResolveEnabled(skill.Id) is null, "Imported packages require enablement.");
        Require(library.ReadMarkdown(skill.Id) == markdown, "Preserve original SKILL.md on import.");
        library.SetEnabled(skill.Id, true);
        var reopened = new SkillLibrary(libraryPath);
        skill = reopened.ResolveEnabled(skill.Id) ?? throw new InvalidOperationException("Enablement did not persist.");
        var prompt = reopened.GetChatInstructions(skill);
        Require(prompt.Contains("This is the bundled guide.", StringComparison.Ordinal) &&
            !prompt.Contains("Script fixture", StringComparison.Ordinal), "Add reference text to chat while keeping scripts inert.");

        var zipPath = Path.Combine(directory, "export.zip");
        reopened.Export(skill.Id, zipPath);
        var transferred = new SkillLibrary(Path.Combine(directory, "Transfer")).ImportArchive(zipPath);
        Require(transferred.Version == "2.0.0" && transferred.Files.SequenceEqual(["references/guide.md", "scripts/helper.ps1"]),
            "Preserve skill metadata and bundled files through ZIP transfer.");

        foreach (var path in new[] { "references/../../outside.txt", "references/memo.txt:secret", "references/NUL.txt" })
        {
            var badZip = Path.Combine(directory, $"invalid-{Guid.NewGuid():N}.zip");
            using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                using (var writer = new StreamWriter(archive.CreateEntry("SKILL.md").Open()))
                    writer.Write(markdown);
                using (var writer = new StreamWriter(archive.CreateEntry(path).Open()))
                    writer.Write("Invalid path fixture.");
            }
            try
            {
                library.ImportArchive(badZip);
                throw new InvalidOperationException($"Accepted an invalid package path: {path}");
            }
            catch (InvalidDataException) { }
        }
        Require(library.GetSkills().Count == bundled.Count - 1 && !File.Exists(Path.Combine(directory, "outside.txt")),
            "Reject invalid packages without importing a skill or writing to an external path.");
        Console.WriteLine("Skill lifecycle, enablement, references, ZIP transfer, and path scoping passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
