using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arcanum.Desktop;

internal sealed record BrowserLibraryEntry(string Address, string Title, DateTimeOffset SavedAt)
{
    [JsonIgnore]
    public DateTime LocalTime => SavedAt.LocalDateTime;

    internal static string PageTitle(Uri address, string? title)
    {
        var text = string.Join(" ", (title ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? address.Host : text[..Math.Min(text.Length, 200)];
    }
}

internal sealed class BrowserBookmarks
{
    private const int Capacity = 1000;
    private readonly string path;
    private readonly Dictionary<string, BrowserLibraryEntry> entries = new(StringComparer.Ordinal);

    internal BrowserBookmarks(string dataDirectory)
    {
        path = Path.Combine(dataDirectory, "browser-bookmarks.json");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
                return;
            foreach (var entry in (JsonSerializer.Deserialize<BrowserLibraryEntry[]>(File.ReadAllText(path)) ?? []).Take(Capacity))
                if (entry is not null && Uri.TryCreate(entry.Address, UriKind.Absolute, out var address) && CanBookmark(address))
                    entries[address.AbsoluteUri] = new(address.AbsoluteUri, BrowserLibraryEntry.PageTitle(address, entry.Title), entry.SavedAt);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read browser bookmarks ({0}).", error.GetType().Name);
        }
    }

    internal event Action? Changed;
    internal IReadOnlyList<BrowserLibraryEntry> GetRecent() => entries.Values.OrderByDescending(entry => entry.SavedAt).ToArray();
    internal static bool CanBookmark(Uri address) => BrowserTabView.IsWebAddress(address) && address.AbsoluteUri.Length <= 2048;
    internal bool Contains(Uri address) => entries.ContainsKey(address.AbsoluteUri);

    internal bool Toggle(Uri address, string? title)
    {
        if (Contains(address))
            return Remove(address);
        if (!CanBookmark(address) || entries.Count >= Capacity)
            return false;
        var entry = new BrowserLibraryEntry(address.AbsoluteUri, BrowserLibraryEntry.PageTitle(address, title), DateTimeOffset.UtcNow);
        Save(entries.Values.Append(entry));
        entries.Add(entry.Address, entry);
        Changed?.Invoke();
        return true;
    }

    internal bool Remove(Uri address)
    {
        if (!Contains(address))
            return false;
        Save(entries.Values.Where(entry => !string.Equals(entry.Address, address.AbsoluteUri, StringComparison.Ordinal)));
        entries.Remove(address.AbsoluteUri);
        Changed?.Invoke();
        return true;
    }

    private void Save(IEnumerable<BrowserLibraryEntry> bookmarks)
    {
        var pending = path + ".tmp";
        File.WriteAllText(pending, JsonSerializer.Serialize(bookmarks));
        File.Move(pending, path, overwrite: true);
    }
}
