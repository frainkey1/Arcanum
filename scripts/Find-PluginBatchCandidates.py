"""Screen public MCP registry metadata for Arcanum qualification candidates."""
import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import runpy


SCRIPT = Path(__file__).resolve()
DISCOVERY = runpy.run_path(str(SCRIPT.with_name("Build-PluginCatalog.py")))
REGISTRY = "https://registry.modelcontextprotocol.io/v0.1/servers"


def fetch(term, pages):
    seen = []
    query = {"version": "latest", "limit": 100, "search": term}
    for _ in range(pages):
        page = DISCOVERY["get_json"](REGISTRY, **query)
        seen.extend(page.get("servers", []))
        cursor = page.get("metadata", {}).get("nextCursor")
        if not cursor:
            break
        query["cursor"] = cursor
    return seen


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--pages", type=int, choices=range(1, 9), default=4)
    args = parser.parse_args()
    search_terms = sorted({term for terms in DISCOVERY["TOPICS"].values() for term in terms})
    discovery_path = SCRIPT.parents[1] / "src/LocalServices/PluginDiscoveryPicks.json"
    catalogs = json.loads(discovery_path.read_text(encoding="utf-8"))
    stars = {DISCOVERY["repo_key"](entry["ProjectPage"]): entry["Stars"] for entry in catalogs["Popular"]}
    records = {}
    failed_searches = []
    with ThreadPoolExecutor(max_workers=6) as pool:
        jobs = {term: pool.submit(fetch, term, args.pages) for term in search_terms}
        for term, job in jobs.items():
            try:
                for item in job.result():
                    server = item.get("server", {})
                    if server.get("name"):
                        records[server["name"]] = item
            except (OSError, ValueError) as error:
                failed_searches.append({"Query": term, "Error": str(error)})

    counts = Counter()
    candidates = {}
    for item in records.values():
        server = item["server"]
        description = server.get("description", "")
        state = item.get("_meta", {}).get("io.modelcontextprotocol.registry/official", {})
        if state.get("status") != "active":
            counts["inactive"] += 1
            continue
        if not DISCOVERY["fits"](description):
            counts["paid-only or out of scope"] += 1
            continue
        project = DISCOVERY["https_link"](server.get("repository", {}).get("url"))
        popularity = stars.get(DISCOVERY["repo_key"](project)) if project else None
        usable = False
        for package in server.get("packages", []):
            kind = package.get("registryType")
            name = package.get("identifier")
            if (kind not in ("npm", "pypi", "mcpb") or not name
                    or package.get("transport", {}).get("type") != "stdio"):
                continue
            if any(setting.get("isRequired") for setting in package.get("environmentVariables", [])):
                counts["package requires configuration"] += 1
                continue
            usable = True
            key = kind, name.casefold()
            row = {"RegistryId": server["name"], "Name": server.get("title") or server["name"].split("/")[-1],
                   "Description": description, "ProjectPage": project, "Stars": popularity,
                   "Category": "Popular" if popularity else "Practical", "Package": package}
            if key not in candidates or (popularity or 0) > (candidates[key]["Stars"] or 0):
                candidates[key] = row
        if not usable:
            counts["no ready-to-review local package"] += 1

    rows = sorted(candidates.values(), key=lambda row: (-(row["Stars"] or 0), row["Name"].casefold()))
    report = {"RegistryServers": len(records), "ScreenedCandidates": len(rows),
              "Exclusions": dict(counts), "FailedSearches": failed_searches, "Candidates": rows}
    args.output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Screened {len(records)} registry servers, found {len(rows)} package candidates, "
          f"and recorded {len(failed_searches)} failed searches.")


if __name__ == "__main__":
    main()
