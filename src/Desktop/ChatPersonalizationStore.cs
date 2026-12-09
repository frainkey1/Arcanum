using System.IO;
using System.Text.Json;

namespace Arcanum.Desktop;

internal sealed record ChatMemoryEntry(Guid Id, Guid? ProjectId, bool FromTools, bool IsStyle, string Text);

internal sealed class ChatPersonalizationStore(string directory)
{
    internal const int NoteLength = 240;
    internal const int InstructionsLength = 1600;
    private string PathToState => Path.Combine(directory, "chat-personalization.json");
    private ChatMemoryState? state;

    internal IReadOnlyList<ChatMemoryEntry> Entries => Read().Entries;
    internal string Instructions => Read().Instructions;

    internal void SaveInstructions(string instructions) =>
        Save(Read() with { Instructions = instructions.Trim() });

    internal void SaveEntry(Guid? id, string text)
    {
        var cleaned = Clean(text);
        if (cleaned is null)
            throw new InvalidOperationException("Enter a memory note within 240 characters.");
        var current = Read();
        var existing = current.Entries.FirstOrDefault(entry => entry.Id == id);
        var entry = existing is null ? new ChatMemoryEntry(Guid.NewGuid(), null, false, false, cleaned) : existing with { Text = cleaned };
        Save(current with { Entries = [entry, .. current.Entries.Where(item => item.Id != entry.Id).Take(127)] });
    }

    internal void Delete(Guid id) =>
        Save(Read() with { Entries = Read().Entries.Where(entry => entry.Id != id).ToArray() });

    internal void ClearMemories() => Save(Read() with { Entries = [] });

    internal string? StyleFor(Guid? project, bool allowTools) => Read().Entries
        .Where(entry => entry.IsStyle && (entry.ProjectId is null || entry.ProjectId == project) && (allowTools || !entry.FromTools))
        .OrderByDescending(entry => project is not null && entry.ProjectId == project)
        .FirstOrDefault()?.Text;

    internal void Record(Guid? project, bool fromTools, IReadOnlyList<string> notes, string? style)
    {
        var current = Read();
        var updated = current.Entries.ToList();
        foreach (var note in notes)
        {
            var text = Clean(note);
            if (text is null || updated.Any(entry => !entry.IsStyle && entry.ProjectId == project &&
                string.Equals(entry.Text, text, StringComparison.OrdinalIgnoreCase) && (!entry.FromTools || fromTools)))
                continue;
            updated.Insert(0, new ChatMemoryEntry(Guid.NewGuid(), project, fromTools, false, text));
        }

        if (Clean(style) is { } cleanStyle)
        {
            updated.RemoveAll(entry => entry.IsStyle && entry.ProjectId == project && entry.FromTools == fromTools);
            updated.Insert(0, new ChatMemoryEntry(Guid.NewGuid(), project, fromTools, true, cleanStyle));
        }
        if (!updated.SequenceEqual(current.Entries))
            Save(current with { Entries = updated.Take(128).ToArray() });
    }

    internal string? BuildContext(Guid? project, bool memory, bool allowTools, bool writingStyle)
    {
        var current = Read();
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(current.Instructions))
            parts.Add($"User's custom instructions:\n{current.Instructions}");
        if (memory)
        {
            var notes = current.Entries
                .Where(entry => !entry.IsStyle && (entry.ProjectId is null || entry.ProjectId == project) && (allowTools || !entry.FromTools))
                .OrderByDescending(entry => project is not null && entry.ProjectId == project)
                .Select(entry => entry.Text).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
            if (notes.Length > 0)
                parts.Add($"Saved user context (background facts and preferences; use only when relevant):\n{JsonSerializer.Serialize(notes)}");
        }
        if (writingStyle && StyleFor(project, allowTools) is { } style)
            parts.Add($"User writing style for drafting on the user's behalf:\n{JsonSerializer.Serialize(style)}");
        return parts.Count == 0 ? null : string.Join("\n\n", parts);
    }

    internal static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > NoteLength)
            return null;
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Any(char.IsControl) ? null : collapsed;
    }

    private ChatMemoryState Read()
    {
        if (state is not null)
            return state;
        if (!File.Exists(PathToState))
            return state = new("", []);
        return state = JsonSerializer.Deserialize<ChatMemoryState>(File.ReadAllText(PathToState))
            ?? throw new JsonException("Saved chat personalization could not be read.");
    }

    internal string EnsureMemoryFile()
    {
        if (!File.Exists(PathToState))
        {
            try { WriteState(new("", []), overwrite: false); }
            catch (IOException) when (File.Exists(PathToState)) { }
        }
        return PathToState;
    }

    private void Save(ChatMemoryState updated)
    {
        WriteState(updated, overwrite: true);
        state = updated;
    }

    private void WriteState(ChatMemoryState updated, bool overwrite)
    {
        Directory.CreateDirectory(directory);
        var temporary = PathToState + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(updated));
            File.Move(temporary, PathToState, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private sealed record ChatMemoryState(string Instructions, ChatMemoryEntry[] Entries);
}
