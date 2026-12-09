using System.IO;
using System.Text.Json;
using Arcanum.Desktop;

internal static class ChatPersonalizationChecks
{
    public static void Run(string scratch)
    {
        var data = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
        var store = new ChatPersonalizationStore(data);
        var project = Guid.NewGuid();

        using var result = JsonDocument.Parse("""
            {"notes":[
                {"fact":"Prefers circular knitting needles.","evidence":"I prefer circular knitting needles"},
                {"fact":"Lives in London.","evidence":"I live in London"}
            ],"style":""}
            """);
        var grounded = MainWindow.GroundedNotes(result.RootElement, "I prefer circular knitting needles for my projects.");
        if (grounded is not ["Prefers circular knitting needles."])
            throw new InvalidOperationException("Learned notes must be supported by an exact user quote.");

        store.Record(null, false, grounded, "Uses short sentences.");
        store.Record(project, true, ["Prefers the naming conventions in this project."], null);
        store.SaveInstructions("Use examples when helpful.");

        store = new ChatPersonalizationStore(data);
        var ordinary = store.BuildContext(null, memory: true, allowTools: true, writingStyle: false)!;
        if (!ordinary.Contains("circular knitting needles") || !ordinary.Contains("Use examples") ||
            ordinary.Contains("naming conventions") || ordinary.Contains("short sentences"))
            throw new InvalidOperationException("Default chat context must keep project and writing style data out.");
        var scoped = store.BuildContext(project, memory: true, allowTools: true, writingStyle: true)!;
        if (!scoped.Contains("naming conventions") || !scoped.Contains("short sentences"))
            throw new InvalidOperationException("Enabled, scoped personalization should appear in the prompt.");
        if (store.BuildContext(project, memory: true, allowTools: false, writingStyle: false)!.Contains("naming conventions"))
            throw new InvalidOperationException("Tool-derived memories must respect the tool toggle.");

        var first = store.Entries.First(entry => !entry.IsStyle && entry.ProjectId is null);
        store.SaveEntry(first.Id, "Prefers bamboo knitting needles.");
        if (!store.BuildContext(null, true, false, false)!.Contains("bamboo knitting needles"))
            throw new InvalidOperationException("Edits should update the prompt.");
        store.Delete(first.Id);
        if (store.BuildContext(null, true, false, false)!.Contains("bamboo knitting needles"))
            throw new InvalidOperationException("Deleted entries must stay out of the prompt.");
        store.ClearMemories();
        store = new ChatPersonalizationStore(data);
        if (store.Entries.Count != 0 || store.BuildContext(project, true, true, true) is not { } after ||
            !after.Contains("Use examples") || after.Contains("short sentences"))
            throw new InvalidOperationException("Deleting learned data should preserve independent custom instructions.");
        Console.WriteLine("Chat memory grounding, project isolation, tool and writing toggles, editing, deletion, and reload passed.");
    }
}
