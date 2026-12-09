using System.IO;
using Arcanum.Desktop;

internal static class BrowserAddressChecks
{
    internal static void Run(string directory)
    {
        const string storeId = "gebbhagfogifgggkldgodflihgfeippi";
        Verify(ChromeWebStore.ListingId($"https://chromewebstore.google.com/detail/return-youtube-dislike/{storeId}?hl=en") == storeId &&
            ChromeWebStore.ListingId($"https://chromewebstore.google.com/detail/{storeId}") == storeId &&
            ChromeWebStore.ListingId($"https://chromewebstore.google.com.example.org/detail/{storeId}") is null &&
            ChromeWebStore.ListingId($"https://chromewebstore.google.com@elsewhere.test/detail/{storeId}") is null &&
            ChromeWebStore.ListingId($"http://chromewebstore.google.com/detail/{storeId}") is null,
            "Chrome Web Store installation should use the current official HTTPS listing.");
        Verify(ChromeWebStore.PackageAddress(storeId, "145.0.3800.1 stable").Host == "clients2.google.com" &&
            ChromeWebStore.IsPackageSource(new Uri("https://clients2.googleusercontent.com/crx/example")) &&
            !ChromeWebStore.IsPackageSource(new Uri("https://clients2.googleusercontent.com.example.org/crx/example")),
            "Store package URLs should use the official update service and trusted download hosts.");
        var extensionFolder = Directory.CreateDirectory(Path.Combine(directory, "extension-update-access")).FullName;
        BrowserExtensionManifest Manifest(string access)
        {
            File.WriteAllText(Path.Combine(extensionFolder, "manifest.json"),
                "{\"manifest_version\":3,\"name\":\"Update check\",\"version\":\"1.0\"," + access + "}");
            return BrowserExtensionManifest.Read(extensionFolder);
        }
        var previous = Manifest(""" "permissions":["storage"],"content_scripts":[{"matches":["https://www.youtube.com/*"],"js":["first.js"]}] """);
        Verify(!Manifest(""" "permissions":["storage"],"content_scripts":[{"matches":["https://www.youtube.com/*"],"js":["second.js"]}] """)
                   .ExpandsAccess(previous) &&
               Manifest(""" "permissions":["storage"],"optional_host_permissions":["<all_urls>"] """).ExpandsAccess(previous) &&
               Manifest(""" "permissions":["storage"],"content_scripts":[{"matches":["https://www.youtube.com/*"],"js":["first.js"],"all_frames":true}] """)
                   .ExpandsAccess(previous), "Extension updates should identify newly requested privileges and expanded script scope.");
        var profile = Directory.CreateDirectory(Path.Combine(directory, "browser-address-history")).FullName;
        var history = new BrowserAddressHistory(profile);
        history.Record("https://github.com/frainkey1/Arcanum?private=value#session");
        history.Record("https://github.com/frainkey1/Arcanum");
        history.Record("https://github.blog/news");
        history.Record("https://duckduckgo.com/?q=private+term");
        history.Record("file:///C:/private.html");

        var reopened = new BrowserAddressHistory(profile);
        var visitedPage = reopened.GetRecent().Single(page => page.Address.Contains("?private=", StringComparison.Ordinal));
        Verify(visitedPage.Address == "https://github.com/frainkey1/Arcanum?private=value#session",
            "The History menu should preserve the exact link independently of autocomplete.");
        Verify(reopened.Suggest("git").Select(uri => uri.AbsoluteUri).SequenceEqual(
            ["https://github.com/frainkey1/Arcanum", "https://github.blog/news"]), "Matching sites should persist and rank by visits.");
        Verify(reopened.Suggest("github.com/fra").Single().AbsoluteUri == "https://github.com/frainkey1/Arcanum",
            "URL prefixes should match visited paths without query strings or fragments.");
        Verify(reopened.Suggest("duck").Count == 0 && reopened.Suggest("file").Count == 0 &&
            reopened.Suggest("git commands").Count == 0, "Search results, file URLs and multiword searches should not appear in URL history.");
        Verify(!BrowserTabView.IsPredictionQuery("github.com/fra") && !BrowserTabView.IsPredictionQuery("https://github") &&
            !BrowserTabView.IsPredictionQuery("git?token=value") && BrowserTabView.IsPredictionQuery("git commands"),
            "URL-like text should stay local while search phrases can use DuckDuckGo.");
        Verify(BrowserTabView.ResolveNavigationInput("github.com/frainkey1")?.AbsoluteUri == "https://github.com/frainkey1",
            "Entering a complete URL should still navigate directly.");
        var bookmarks = new BrowserBookmarks(profile);
        var savedAddress = new Uri(visitedPage.Address);
        Verify(bookmarks.Toggle(savedAddress, "Arcanum") && bookmarks.Contains(savedAddress),
            "Bookmarking a page should add its full URL.");
        reopened.Clear();
        Verify(reopened.Suggest("git").Count == 0 && reopened.GetRecent().Count == 0 &&
            new BrowserAddressHistory(profile).Suggest("git").Count == 0,
            "Clearing suggestions should remove both the live index and its persisted history.");
        var reopenedBookmarks = new BrowserBookmarks(profile);
        Verify(reopenedBookmarks.GetRecent().Single() is { Title: "Arcanum" } saved && saved.Address == visitedPage.Address,
            "Bookmarks should survive clearing history and reopening the app.");
        Verify(reopenedBookmarks.Remove(savedAddress) && new BrowserBookmarks(profile).GetRecent().Count == 0,
            "Removing a bookmark should persist across restarts.");
        Console.WriteLine("Browser URL prediction checks passed.");
    }

    private static void Verify(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }
}
