"""Turn a bounded, diverse sample of registry entries into pinned Windows probes."""
import argparse
import collections
import concurrent.futures
import functools
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import sys
import urllib.parse
import urllib.request


ROOT = Path(__file__).resolve().parents[1]
BUILD = runpy.run_path(str(Path(__file__).with_name("Build-PluginBatch.py")))
PICK = runpy.run_path(str(Path(__file__).with_name("Build-PluginCatalog.py")))
PAID = re.compile(r"\b(?:pay per call|pay-per-call|then pay|paid tier required|payment required)\b", re.I)
LOCAL = re.compile(r"\b(?:offline|local(?:ly)?|free|no api key|no account)\b", re.I)
TOOLS = re.compile(r"\b(?:csv|json|markdown|text|time|date|calendar|unit|calculator|math|"
                   r"audio|image|spreadsheet|sqlite|pdf|format|hash|uuid|regex|encoding)\b", re.I)
EXCLUDED = re.compile(r"\b(?:credential|proxy|password|scrap(?:e|ing)|impersonat\w*|chain|"
                      r"trading|wallet|bypass|exploit|malware|shell|terminal|remote command|"
                      r"browser|automate|penetration|reconnaissance)\b", re.I)
SPEC = re.compile(r"(?:(?:@[a-z0-9_.-]+)/)?[a-z0-9][a-z0-9_.-]*\Z", re.I)
VERSION = re.compile(r"\d[a-z0-9_.+-]{0,79}\Z", re.I)


def select(rows, known, count):
    groups = []
    for kind, quota in (("pypi", count // 4), ("npm", count - count // 4)):
        candidates = []
        for row in rows:
            p = row["Package"]
            ident, version = p.get("identifier", ""), p.get("version", "")
            summary = row["Description"]
            if (p.get("registryType") != kind or not SPEC.fullmatch(ident) or not VERSION.fullmatch(version)
                    or ident.casefold() in known or not summary or EXCLUDED.search(summary)
                    or "Real local JSON analysis of" in summary or not PICK["fits"](summary)):
                continue
            candidates.append(row)
        groups.append((quota, sorted(candidates, key=lambda row: (
            not bool(row.get("Stars")), not bool(LOCAL.search(row["Description"])),
            not bool(TOOLS.search(row["Description"])), -(row.get("Stars") or 0), row["Name"].casefold()))))

    selected, repositories, owners = [], set(), collections.Counter()
    for quota, group in groups:
        accepted = 0
        for row in group:
            if accepted == quota:
                break
            ident = row["Package"]["identifier"]
            project = row.get("ProjectPage")
            key = PICK["repo_key"](project) if project else ident.casefold()
            owner = PICK["owner_key"](project) if project else ident.split("/")[0].casefold()
            if key in repositories or owners[owner] >= 4:
                continue
            repositories.add(key)
            owners[owner] += 1
            selected.append(row)
            accepted += 1
        if accepted != quota:
            raise ValueError(f"Only found {accepted} distinct projects for a group of {quota}.")
    return selected


def process(command, cwd):
    options = {"cwd": cwd, "capture_output": True, "text": True, "encoding": "utf-8", "errors": "replace",
               "timeout": 55}
    if os.name == "nt":
        options["creationflags"] = subprocess.CREATE_NO_WINDOW
    completed = subprocess.run(command, **options)
    if completed.returncode:
        detail = " ".join((completed.stderr or completed.stdout).split())[:350]
        raise ValueError(detail or f"Package resolution exited {completed.returncode}.")


@functools.lru_cache(maxsize=None)
def pinned_npm(url, integrity):
    # The existing downloader checks npm's SHA-512 before storing our own SHA-256.
    artifact = BUILD["RECIPES"]["npm_artifact"](("", {"resolved": url, "integrity": integrity}))
    return artifact["Sha256"]


@functools.lru_cache(maxsize=None)
def wheel_release(name, version):
    url = f"https://pypi.org/pypi/{name}/{version}/json"
    with urllib.request.urlopen(url, timeout=12) as response:
        data = json.load(response)
    return {item["filename"]: item for item in data["urls"] if not item["yanked"]}


def make_node(row, folder, runtime):
    pkg = row["Package"]
    name, version = pkg["identifier"], pkg["version"]
    (folder / "package.json").write_text('{"name":"arcanum-probe","version":"1.0.0","private":true}', encoding="utf-8")
    npm = ["cmd.exe", "/d", "/c", "npm.cmd"] if os.name == "nt" else ["npm"]
    process([*npm, "install", "--package-lock-only", "--ignore-scripts", "--no-audit", "--no-fund",
             "--registry", "https://registry.npmjs.org/", "--save-exact", f"{name}@{version}"], folder)
    dependencies = json.loads((folder / "package-lock.json").read_text(encoding="utf-8"))["packages"]
    target = "node_modules/" + name
    info = dependencies[target]
    bins = info.get("bin", {})
    expected = name.rsplit("/", 1)[-1]
    start = bins.get(expected) or (next(iter(bins.values())) if len(bins) == 1 else None)
    if info.get("version") != version or not start or not start.endswith((".js", ".mjs", ".cjs")):
        raise ValueError("No unambiguous JavaScript CLI entry in the pinned npm release.")
    choice = urllib.parse.urlsplit(start)
    if choice.scheme or start.startswith(("/", "\\")) or ".." in re.split(r"[/\\]", start):
        raise ValueError("Unsafe JavaScript CLI path.")
    artifacts = []
    for path, package in dependencies.items():
        if not path or not BUILD["supports_windows"](package, "os", "win32") or not BUILD["supports_windows"](package, "cpu", "x64"):
            continue
        url, integrity = package.get("resolved", ""), package.get("integrity", "")
        if (package.get("link") or not url.startswith("https://registry.npmjs.org/")
                or not integrity.startswith("sha512-")):
            raise ValueError(f"{path} needs links or a nonstandard archive source.")
        artifacts.append((path, url, integrity))
    if not 1 <= len(artifacts) <= 192:
        raise ValueError(f"Recipe requires {len(artifacts)} dependency archives.")
    return {"Kind": "node", "Entrypoint": target + "/" + start, "Requirement": runtime["Requirement"],
            "Runtime": runtime["Runtime"], "Packages": [
                {"Url": url, "Sha256": pinned_npm(url, integrity), "Target": path} for path, url, integrity in artifacts]}


def make_python(row, folder, runtime):
    import configparser
    import zipfile

    pkg = row["Package"]
    name, version = pkg["identifier"], pkg["version"]
    process([sys.executable, "-m", "pip", "download", "--only-binary=:all:", "--disable-pip-version-check",
             "--index-url", "https://pypi.org/simple", "--timeout", "8", "--retries", "1", "--dest", str(folder),
             f"{name}=={version}"], folder)
    wheels = sorted(folder.glob("*.whl"))
    root = re.sub(r"[-_.]+", "_", name).casefold()
    own = next((wheel for wheel in wheels if wheel.name.casefold().startswith(root + "-" + version.lower() + "-")), None)
    if not own or not 1 <= len(wheels) <= 192:
        raise ValueError("No suitable pinned wheel set was resolved for Windows.")
    with zipfile.ZipFile(own) as archive:
        names = archive.namelist()
        metadata = next((path for path in names if path.endswith(".dist-info/entry_points.txt")), None)
        if not metadata:
            raise ValueError("The wheel does not declare a console entry point.")
        config = configparser.ConfigParser(interpolation=None)
        config.read_string(archive.read(metadata).decode())
        scripts = dict(config["console_scripts"]) if config.has_section("console_scripts") else {}
        mcp_scripts = [value for key, value in scripts.items() if "mcp" in key]
        target = mcp_scripts[0] if len(mcp_scripts) == 1 else (next(iter(scripts.values())) if len(scripts) == 1 else "")
        module, _, start = target.partition(":")
        path = module.replace(".", "/")
        source = next((filename for filename in (f"{path}.py", f"{path}/__main__.py") if filename in names), None)
        if not source or not re.fullmatch(r"[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*", module) or not re.search(
                rf"if __name__\s*==\s*['\"]__main__['\"]:\s*{re.escape(start)}\(", archive.read(source).decode()):
            raise ValueError("The wheel requires a console-script wrapper or an explicit launch configuration.")
    artifacts = []
    for wheel in wheels:
        wheel_name, wheel_version, *_ = wheel.name.split("-")
        product = wheel_release(wheel_name, wheel_version)[wheel.name]
        with wheel.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        if digest != product["digests"]["sha256"]:
            raise ValueError(f"Wheel checksum mismatch: {wheel.name}")
        artifacts.append({"Url": product["url"], "Sha256": digest})
    return {"Kind": "python", "Entrypoint": module, "Requirement": runtime["Requirement"],
            "Runtime": runtime["Runtime"], "Packages": artifacts}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("shortlist", type=Path)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--count", type=int, default=100, metavar="4–500")
    parser.add_argument("--exclude-report", type=Path, action="append", default=[])
    args = parser.parse_args()
    if not 4 <= args.count <= 500:
        parser.error("--count must be between 4 and 500.")
    directory = args.directory.resolve()
    directory.mkdir(parents=True, exist_ok=True)
    catalog = json.loads((ROOT / "src/LocalServices/OneClickPlugins.json").read_text(encoding="utf-8"))
    runtimes = {item["Recipe"]["Kind"]: item["Recipe"] for item in catalog if item.get("Recipe", {}).get("Runtime")}
    known = set()
    for item in catalog:
        recipe = item.get("Recipe", {})
        if recipe.get("Kind") == "node":
            parts = recipe["Entrypoint"].split("/")
            known.add("/".join(parts[1:3] if parts[1].startswith("@") else parts[1:2]).casefold())
        if recipe.get("Kind") == "python":
            module = recipe["Entrypoint"].removesuffix("_mcp")
            known.add(module.replace("_", "-").casefold())
    for report in args.exclude_report:
        known.update(row["Package"].casefold() for row in json.loads(report.read_text(encoding="utf-8")))
    rows = json.loads(args.shortlist.read_text(encoding="utf-8"))["Candidates"]
    selected = select(rows, known, args.count)
    (directory / "selected.json").write_text(json.dumps(selected, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    def prepare(row):
        package = row["Package"]
        name, version, kind = package["identifier"], package["version"], package["registryType"]
        slug = re.sub(r"[^a-z0-9]+", "-", name.lower()).strip("-")
        identity = f"catalog-{slug}-{hashlib.sha256((kind + ':' + name).encode()).hexdigest()[:8]}"
        if PAID.search(row["Description"]):
            return {"Id": identity, "Package": name, "Version": version, "Status": "paid-only"}, None
        work = directory / "resolution" / identity
        work.mkdir(parents=True, exist_ok=True)
        try:
            recipe = make_node(row, work, runtimes["node"]) if kind == "npm" else make_python(row, work, runtimes["python"])
            entry = {"Id": identity, "Name": row["Name"][:128], "Description": row["Description"][:400],
                     "Category": row["Category"], "Version": version, "ProjectPage": row.get("ProjectPage"), "Recipe": recipe}
            return {"Id": identity, "Package": name, "Version": version, "Status": "prepared"}, {"Entry": entry}
        except subprocess.TimeoutExpired:
            return {"Id": identity, "Package": name, "Version": version, "Status": "setup-timeout",
                    "Reason": "Dependency resolution exceeded 55 seconds."}, None
        except (OSError, ValueError, KeyError) as error:
            return {"Id": identity, "Package": name, "Version": version, "Status": "setup-blocked",
                    "Reason": str(error)[:420]}, None

    outcomes, probes = [], []
    checkpoints = (directory / "setup-results.jsonl").open("w", encoding="utf-8")
    with checkpoints, concurrent.futures.ThreadPoolExecutor(max_workers=10) as pool:
        jobs = [pool.submit(prepare, row) for row in selected]
        for job in concurrent.futures.as_completed(jobs):
            outcome, probe = job.result()
            outcomes.append(outcome)
            checkpoints.write(json.dumps(outcome, ensure_ascii=False) + "\n")
            checkpoints.flush()
            if probe:
                probes.append(probe)
            print(f"{len(outcomes)}/{len(selected)} {outcome['Status']} {outcome['Package']}", flush=True)
    probes.sort(key=lambda item: item["Entry"]["Id"])
    (directory / "setup-results.json").write_text(json.dumps(outcomes, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    for index in range(0, len(probes), 5):
        (directory / f"probes-{index // 5 + 1:02}.json").write_text(
            json.dumps(probes[index:index + 5], ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Screened {len(outcomes)}, prepared {len(probes)} for sandbox startup checks.")


if __name__ == "__main__":
    main()
