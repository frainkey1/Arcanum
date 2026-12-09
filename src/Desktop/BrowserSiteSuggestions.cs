namespace Arcanum.Desktop;

internal static class BrowserSiteSuggestions
{
    internal sealed record Site(string Title, Uri Address)
    {
        internal Site(string title, string host) : this(title, new Uri($"https://{host}/")) { }
    }

    private static readonly Site[] Sites =
    [
        new("YouTube", "www.youtube.com"),
        new("Wikipedia", "www.wikipedia.org"),
        new("Google", "www.google.com"),
        new("DuckDuckGo", "duckduckgo.com"),
        new("GitHub", "github.com"),
        new("GitLab", "gitlab.com"),
        new("Stack Overflow", "stackoverflow.com"),
        new("Microsoft", "www.microsoft.com"),
        new("Apple", "www.apple.com"),
        new("ChatGPT", "chatgpt.com"),
        new("Reddit", "www.reddit.com"),
        new("Discord", "discord.com"),
        new("Twitch", "www.twitch.tv"),
        new("Instagram", "www.instagram.com"),
        new("Facebook", "www.facebook.com"),
        new("LinkedIn", "www.linkedin.com"),
        new("Netflix", "www.netflix.com"),
        new("Spotify", "open.spotify.com"),
        new("Amazon", "www.amazon.com"),
        new("eBay", "www.ebay.com"),
        new("Internet Archive", "archive.org")
    ];

    internal static IEnumerable<Site> Match(string query, IReadOnlyList<Uri> history)
    {
        var seen = history.Select(AddressKey).ToHashSet(StringComparer.Ordinal);
        return Sites.Where(site => !seen.Contains(AddressKey(site.Address)) &&
                (site.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
                    BrowserAddressHistory.MatchRank(site.Address, query) >= 0))
            .Take(3);
    }

    private static string AddressKey(Uri uri)
    {
        var authority = uri.Authority.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Authority[4..] : uri.Authority;
        return authority + uri.AbsolutePath;
    }
}
