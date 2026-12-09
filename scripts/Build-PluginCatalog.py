"""Refresh Arcanum's offline plugin discovery lists using public metadata."""
import concurrent.futures
from collections import Counter
import json
import re
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
EXPLICIT_PAID = re.compile(
    r"\b(?:paid[- ]only|subscription[- ]only|trial[- ]only|only (?:a )?free trial|"
    r"free trial only|requires? (?:an? )?(?:paid (?:plan|account|subscription|api key)|active subscription)|"
    r"(?:paid (?:plan|account|subscription|api key)|subscription) (?:is )?required)\b", re.I)
FREE = re.compile(r"\b(?:free tier|free plan|no paid (?:plan|subscription|api key)|no subscription)\b", re.I)
COLLECTION = re.compile(
    r"\b(?:curated list|collection of (?:mcp|servers)|"
    r"directory of (?:mcp|servers)|list of (?:mcp servers|servers)|"
    r"template(?: for| to)|starter template|demo server|test server|"
    r"example server|hello[ -]world|awesome list|tutorial|open-source curriculum|"
    r"mcp reference implementations|fullstack mcp framework)\b", re.I)
MCP = re.compile(r"\b(?:mcp|model context protocol)\b", re.I)
EXCLUDE_TOPICS = re.compile(r"\b(?:exploit|payload generation|penetration testing|offensive security|"
                            r"phishing|malware|vulnerability exploitation|vulnerability scanner)\b", re.I)
TOPICS = {
    "Files and documents": ("filesystem", "pdf", "markdown", "document", "epub", "excel", "csv", "spreadsheet", "ocr"),
    "Notes and reading": ("obsidian", "notes", "anki", "zotero", "rss", "bookmark", "knowledge"),
    "Code and development": ("git", "github", "code", "testing", "docker", "terminal", "repository"),
    "Data and databases": ("sqlite", "duckdb", "postgres", "mysql", "redis", "database", "json", "analytics"),
    "Browser and web": ("browser", "fetch", "playwright", "web search", "scrape", "webpage"),
    "Media and design": ("blender", "ffmpeg", "image", "video", "audio", "svg", "diagram", "photo"),
    "Planning and utilities": ("calendar", "task", "time", "weather", "calculator", "translate", "clipboard"),
    "Local apps and devices": ("home assistant", "home-assistant", "godot", "android", "windows", "desktop",
                               "kicad", "unity"),
}
STOCK = {
    "https://github.com/microsoft/markitdown",
    "https://github.com/microsoft/playwright-mcp",
    "https://github.com/ahujasid/mcp-for-blender",
    "https://github.com/github/github-mcp-server",
    "https://github.com/modelcontextprotocol/servers",
}


def get_json(base, **query):
    url = base + "?" + urllib.parse.urlencode(query)
    request = urllib.request.Request(url, headers={
        "User-Agent": "Arcanum-catalog-refresh",
        "Accept": "application/json",
    })
    for attempt in range(3):
        try:
            with urllib.request.urlopen(request, timeout=12) as response:
                return json.load(response)
        except (OSError, urllib.error.HTTPError):
            if attempt == 2:
                raise
            time.sleep(2 * (attempt + 1))


def fits(text):
    return bool(text) and not COLLECTION.search(text) and not EXCLUDE_TOPICS.search(text) and (
        not EXPLICIT_PAID.search(text) or bool(FREE.search(text)))


def https_link(value):
    try:
        link = urllib.parse.urlsplit(value or "")
        if link.scheme == "https" and link.hostname and not link.username and not link.password:
            return value
    except ValueError:
        pass
    return None


def repo_key(url):
    parts = urllib.parse.urlsplit(url).path.strip("/").split("/")
    if urllib.parse.urlsplit(url).hostname == "github.com" and len(parts) >= 2:
        return f"https://github.com/{parts[0]}/{parts[1].removesuffix('.git')}".lower()
    return url.rstrip("/").lower()


def owner_key(url):
    path = urllib.parse.urlsplit(url).path.strip("/").split("/")
    return path[0].lower() if urllib.parse.urlsplit(url).hostname == "github.com" else url


def clean(text, limit):
    return " ".join(text.split())[:limit]


def entry(name, description, setup, url, category=None, stars=None):
    return {"Name": clean(name, 150), "Description": clean(description, 450), "Setup": setup,
            "ProjectPage": url, "Category": category, "Stars": stars}


def official_picks(topic):
    category, terms = topic
    rows = {}
    for term in terms:
        data = get_json("https://registry.modelcontextprotocol.io/v0.1/servers",
                        version="latest", limit=100, search=term)
        for item in data.get("servers", []):
            server = item.get("server", {})
            state = item.get("_meta", {}).get("io.modelcontextprotocol.registry/official", {})
            name = server.get("title") or server.get("name", "").split("/")[-1]
            description = server.get("description", "")
            if state.get("status") != "active" or not name or not fits(description):
                continue
            if re.search(r"\b(?:desktop Microsoft Excel|Adobe Creative Cloud|requires? IDA Pro)\b", description, re.I):
                continue
            url = https_link(server.get("repository", {}).get("url"))
            if not url or repo_key(url) in STOCK:
                continue
            packages = server.get("packages") or []
            bundled = any(p.get("registryType") == "mcpb" for p in packages)
            local = any(p.get("registryType") in ("npm", "pypi", "oci", "nuget", "mcpb", "cargo")
                        and p.get("transport", {}).get("type") == "stdio" for p in packages)
            if not bundled and not local:
                continue
            credential = any(v.get("isRequired") and v.get("isSecret")
                             for package in packages for v in package.get("environmentVariables", []))
            if credential and not FREE.search(description):
                continue
            setup = ("MCP bundle available · Check Windows compatibility" if bundled else
                     "Local package · Check Windows setup")
            if credential:
                setup += " · Credentials required"
            # Favor listings that explain their purpose and require less setup.
            relevance = sum(bool(re.search(r"\b" + re.escape(word) + r"\b",
                                           f"{name} {description}", re.I)) for word in terms)
            score = (bundled, not credential, relevance, bool(FREE.search(description)), min(len(description), 130))
            key = repo_key(url)
            if key not in rows or score > rows[key][0]:
                rows[key] = (score, entry(name, description, setup, url, category))
    return [row for _, row in sorted(rows.values(), key=lambda item: item[0], reverse=True)]


def github_picks():
    rows = {}
    for page in range(1, 11):
        data = get_json("https://api.github.com/search/repositories", q="topic:mcp-server archived:false stars:>5",
                        sort="stars", order="desc", per_page=100, page=page)
        for repo in data.get("items", []):
            url = https_link(repo.get("html_url"))
            description = repo.get("description") or ""
            name = repo.get("name") or ""
            text = f"{name} {description}"
            if not url or not fits(description) or not MCP.search(text) or repo_key(url) in STOCK:
                continue
            if re.search(r"\b(?:beginners|marketplace|directory|aggregator|sdk|framework|registry|gateway)\b",
                         name.replace("-", " "), re.I) or re.search(r"\bIDA Pro\b", description, re.I):
                continue
            setup = "Review setup and account requirements"
            if re.search(r"\b(?:local(?:ly)?|self[- ]host(?:ed)?|offline|stdio)\b", description, re.I):
                setup = "Local option · Check Windows setup"
            rows[repo_key(url)] = entry(name, description, setup, url, stars=repo["stargazers_count"])
        if len(rows) >= 496:
            break
    return sorted(rows.values(), key=lambda row: row["Stars"], reverse=True)[:496]


def interleave(groups, limit):
    seen = set()
    result = []
    owners = Counter()
    for index in range(max(map(len, groups), default=0)):
        for group in groups:
            if index >= len(group):
                continue
            row = group[index]
            key = repo_key(row["ProjectPage"])
            owner = owner_key(row["ProjectPage"])
            if key in seen or owners[owner] >= 3:
                continue
            result.append(row)
            seen.add(key)
            owners[owner] += 1
            if len(result) == limit:
                return result
    return result


def main():
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        popular_job = pool.submit(github_picks)
        groups = list(pool.map(official_picks, TOPICS.items()))
        popular = popular_job.result()
    practical = interleave(groups, 495)
    if len(practical) != 495 or len(popular) != 496:
        raise RuntimeError(f"Catalog is short: {len(practical)} practical, {len(popular)} popular. "
                           f"Candidates per category: {[len(g) for g in groups]}")
    target = ROOT / "src" / "LocalServices" / "PluginDiscoveryPicks.json"
    target.write_text(json.dumps({"Practical": practical, "Popular": popular},
                                 ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {len(practical)} practical and {len(popular)} popular listings.")


if __name__ == "__main__":
    main()
