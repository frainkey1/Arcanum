using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Arcanum.Desktop;

internal sealed class BrowserAddressHistory
{
    private const int Capacity = 256;
    private readonly string path;
    private readonly Dictionary<string, Visit> visits = new(StringComparer.Ordinal);

    private sealed record Visit(string Address, DateTimeOffset LastVisited, int Count, string? Title = null);

    internal BrowserAddressHistory(string dataDirectory)
    {
        path = Path.Combine(dataDirectory, "browser-address-suggestions.json");
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024)
                return;
            var saved = JsonSerializer.Deserialize<Visit[]>(File.ReadAllText(path)) ?? [];
            foreach (var visit in saved.Take(Capacity))
                if (visit is { Count: > 0 } && HistoryAddress(visit.Address) is { } uri)
                    visits[uri.AbsoluteUri] = visit with { Address = uri.AbsoluteUri };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read browser address suggestions ({0}).", error.GetType().Name);
        }
    }

    internal void Record(string address, string? title = null)
    {
        if (HistoryAddress(address) is not { } uri)
            return;
        var key = uri.AbsoluteUri;
        var count = visits.TryGetValue(key, out var previous) ? Math.Min(previous.Count, int.MaxValue - 1) + 1 : 1;
        visits[key] = new(key, DateTimeOffset.UtcNow, count, BrowserLibraryEntry.PageTitle(uri, title));
        if (visits.Count > Capacity)
            visits.Remove(visits.Values.MinBy(visit => visit.LastVisited)!.Address);
        try
        {
            var pending = path + ".tmp";
            File.WriteAllText(pending, JsonSerializer.Serialize(visits.Values));
            File.Move(pending, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save browser address suggestions ({0}).", error.GetType().Name);
        }
    }

    internal IReadOnlyList<BrowserLibraryEntry> GetRecent() => visits.Values
        .OrderByDescending(visit => visit.LastVisited)
        .Select(visit => new BrowserLibraryEntry(visit.Address,
            BrowserLibraryEntry.PageTitle(new Uri(visit.Address), visit.Title), visit.LastVisited))
        .ToArray();

    internal IReadOnlyList<Uri> Suggest(string input)
    {
        var prefix = input.Trim();
        if (prefix.Length is < 2 or > 512 || prefix.Any(char.IsWhiteSpace))
            return [];
        return visits.Values
            .Select(visit => (Visit: visit, Uri: SuggestionAddress(new Uri(visit.Address))))
            .Where(item => item.Uri.AbsoluteUri.Length <= 512)
            .GroupBy(item => item.Uri.AbsoluteUri, StringComparer.Ordinal)
            .Select(group => (Uri: group.First().Uri, Rank: MatchRank(group.First().Uri, prefix),
                LastVisited: group.Max(item => item.Visit.LastVisited), Count: group.Sum(item => (long)item.Visit.Count)))
            .Where(item => item.Rank >= 0)
            .OrderBy(item => item.Rank)
            .ThenByDescending(item => item.LastVisited.UtcDateTime.Date)
            .ThenByDescending(item => item.Count)
            .ThenByDescending(item => item.LastVisited)
            .Take(6).Select(item => item.Uri).ToArray();
    }

    internal void Clear()
    {
        File.Delete(path + ".tmp");
        File.Delete(path);
        visits.Clear();
    }

    private static Uri? HistoryAddress(string? value)
    {
        if (value is null || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || !BrowserTabView.IsWebAddress(uri))
            return null;
        if (uri.Host is "duckduckgo.com" or "www.duckduckgo.com" && uri.Query.Length > 0)
            return null;
        if (uri.AbsoluteUri.Length <= 2048)
            return uri;
        var normalized = SuggestionAddress(uri);
        return normalized.AbsoluteUri.Length <= 512 ? normalized : null;
    }

    private static Uri SuggestionAddress(Uri uri) => new UriBuilder(uri) { Query = "", Fragment = "" }.Uri;

    internal static int MatchRank(Uri uri, string prefix)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        var shortAddress = uri.Authority + uri.AbsolutePath;
        var withoutWww = shortAddress.StartsWith("www.", comparison) ? shortAddress[4..] : shortAddress;
        if (uri.Authority.Equals(prefix, comparison) || withoutWww.Equals(prefix + "/", comparison))
            return 0;
        return uri.AbsoluteUri.StartsWith(prefix, comparison) || shortAddress.StartsWith(prefix, comparison) ||
            withoutWww.StartsWith(prefix, comparison) ? 1 : -1;
    }
}
