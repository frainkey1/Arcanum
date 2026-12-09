"""Build pinned one-click recipes from an npm lock and a prebuilt Windows wheelhouse."""
import argparse
import base64
import concurrent.futures
import hashlib
import json
from pathlib import Path
import urllib.request

ROOT = Path(__file__).resolve().parents[1]


def digest(path):
    with path.open("rb") as data:
        return hashlib.file_digest(data, "sha256").hexdigest()


def npm_artifact(item):
    target, package = item
    url = package["resolved"]
    integrity = package["integrity"]
    if not url.startswith("https://registry.npmjs.org/") or not integrity.startswith("sha512-"):
        raise ValueError(f"Unsupported npm package source: {target}")
    content = urllib.request.urlopen(url, timeout=25).read(32 * 1024 * 1024 + 1)
    if len(content) > 32 * 1024 * 1024 or hashlib.sha512(content).digest() != base64.b64decode(integrity[7:]):
        raise ValueError(f"npm package failed its published integrity check: {target}")
    return {"Url": url, "Sha256": hashlib.sha256(content).hexdigest(), "Target": target}


def wheel_artifact(wheel):
    name, version, *_ = wheel.name.split("-")
    with urllib.request.urlopen(f"https://pypi.org/pypi/{name}/{version}/json", timeout=15) as response:
        release = json.load(response)
    asset = next(item for item in release["urls"] if item["filename"] == wheel.name and not item["yanked"])
    actual = digest(wheel)
    if actual != asset["digests"]["sha256"]:
        raise ValueError(f"Wheel failed its published integrity check: {wheel.name}")
    return {"Url": asset["url"], "Sha256": actual}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("npm_lock", type=Path)
    parser.add_argument("wheelhouse", type=Path)
    args = parser.parse_args()
    packages = json.loads(args.npm_lock.read_text(encoding="utf-8"))["packages"]
    node_inputs = [(target, package) for target, package in packages.items()
                   if target and "win32" in package.get("os", ["win32"]) and "x64" in package.get("cpu", ["x64"])]
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        node_packages = list(pool.map(npm_artifact, node_inputs))
        wheels = list(pool.map(wheel_artifact, sorted(args.wheelhouse.glob("*.whl"))))
    node_version = packages["node_modules/@modelcontextprotocol/server-sequential-thinking"]["version"]
    python_version = next(wheel.name.split("-")[1] for wheel in args.wheelhouse.glob("mcp_server_time-*.whl"))
    entries = [
        {
            "Id": "catalog-arithma", "Name": "Arithma", "Description": "Calculate expressions and convert units offline.",
            "Category": "Practical", "Version": "0.4.0", "ProjectPage": "https://github.com/farchanjo/arithma",
            "Url": "https://github.com/farchanjo/arithma/releases/download/v0.4.0/arithma-v0.4.0-windows-v3-x86_64-pc-windows-gnu.zip",
            "Sha256": "030d76aee75d984565c55dfbac156a0c1978387fbbe7064b51cf23a288b6e57e",
            "Recipe": {"Kind": "windows-zip", "Entrypoint": "arithma.exe", "RequiresX64V3": True,
                       "Requirement": "Windows x64 with AVX2"}
        },
        {
            "Id": "catalog-sequential-thinking", "Name": "Sequential Thinking",
            "Description": "Organize a complex problem into steps you can revise as you go.",
            "Category": "Popular", "Version": node_version,
            "ProjectPage": "https://github.com/modelcontextprotocol/servers/tree/main/src/sequentialthinking",
            "Recipe": {"Kind": "node",
                       "Entrypoint": "node_modules/@modelcontextprotocol/server-sequential-thinking/dist/index.js",
                       "NodeExport": "run",
                       "Requirement": "Node.js 24 · Installed by Arcanum on Windows x64",
                       "Runtime": {"Url": "https://nodejs.org/dist/v24.23.0/win-x64/node.exe",
                                   "Sha256": "1a86b01b32f129527aaf4226c334a8f75a0d318fd021c9f05112f3b8bac08c25"},
                       "Packages": node_packages}
        },
        {
            "Id": "catalog-time", "Name": "Time and Timezones",
            "Description": "Check the time in another region and convert times between time zones.",
            "Category": "Practical", "Version": python_version,
            "ProjectPage": "https://github.com/modelcontextprotocol/servers/tree/main/src/time",
            "Recipe": {"Kind": "python", "Entrypoint": "mcp_server_time",
                       "Requirement": "Python 3.14 · Installed by Arcanum on Windows x64",
                       "Runtime": {"Url": "https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip",
                                   "Sha256": "90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159"},
                       "Packages": wheels}
        }
    ]
    target = ROOT / "src" / "LocalServices" / "OneClickPlugins.json"
    catalog = {entry["Id"]: entry for entry in json.loads(target.read_text(encoding="utf-8"))} if target.exists() else {}
    catalog.update({entry["Id"]: entry for entry in entries})
    target.write_text(json.dumps(list(catalog.values()), ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Pinned {len(entries)} plugin recipes with {len(node_packages)} npm packages and {len(wheels)} Python wheels.")


if __name__ == "__main__":
    main()

