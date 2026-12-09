"""Create qualification manifests from pinned npm locks, wheelhouses and Windows release recipes."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path, PurePosixPath
import runpy


SCRIPT = Path(__file__).resolve()
RECIPES = runpy.run_path(str(SCRIPT.with_name("Build-OneClickCatalog.py")))
FITS = runpy.run_path(str(SCRIPT.with_name("Build-PluginCatalog.py")))["fits"]


def supports_windows(config, key, value):
    supported = config.get(key, [])
    positive = [item for item in supported if not item.startswith("!")]
    return f"!{value}" not in supported and (not positive or value in positive or "any" in positive)


def node_recipe(source, inputs, runtime, pool):
    lock = json.loads((inputs / source["Lock"]).read_text(encoding="utf-8"))
    packages = lock["packages"]
    target = "node_modules/" + source["Package"]
    root = packages[target]
    if root["version"] != source["Version"]:
        raise ValueError(f"{target} does not match the requested version")
    artifacts = [(path, config) for path, config in packages.items() if path
                 and supports_windows(config, "os", "win32") and supports_windows(config, "cpu", "x64")]
    if any(config.get("link") or "resolved" not in config for _, config in artifacts):
        raise ValueError(f"{target} needs linked or non-registry packages")
    bin_path = root["bin"][source["Bin"]]
    if PurePosixPath(bin_path).is_absolute() or ".." in PurePosixPath(bin_path).parts:
        raise ValueError(f"{target} has an invalid CLI entry")
    recipe = {"Kind": "node", "Entrypoint": target + "/" + bin_path,
              "Requirement": runtime["Requirement"], "Runtime": runtime["Runtime"],
              "Packages": list(pool.map(RECIPES["npm_artifact"], artifacts))}
    if source.get("NodeExport"):
        recipe["NodeExport"] = source["NodeExport"]
    return recipe


def python_recipe(source, inputs, runtime, pool):
    wheels = sorted((inputs / source["Wheelhouse"]).glob("*.whl"))
    package = source["Package"].replace("-", "_")
    if not any(wheel.name.startswith(f"{package}-{source['Version']}-") for wheel in wheels):
        raise ValueError(f"{package} does not match the requested version")
    return {"Kind": "python", "Entrypoint": source["Module"],
            "Requirement": runtime["Requirement"], "Runtime": runtime["Runtime"],
            "Packages": list(pool.map(RECIPES["wheel_artifact"], wheels))}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sources", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    seeds = SCRIPT.parents[1] / "src/LocalServices/OneClickPlugins.json"
    catalog = json.loads(seeds.read_text(encoding="utf-8"))
    runtimes = {entry["Recipe"]["Kind"]: entry["Recipe"] for entry in catalog if entry.get("Recipe")
                and entry["Recipe"].get("Runtime")}
    sources = json.loads(args.sources.read_text(encoding="utf-8"))
    candidates = []
    with ThreadPoolExecutor(max_workers=8) as pool:
        for source in sources:
            if not FITS(source["Summary"]):
                print(f"SKIP {source['Id']}: description excluded by the discovery filter")
                continue
            kind = source["Kind"]
            entry = {key: source[key] for key in ("Id", "Name", "Description", "Category", "Version", "ProjectPage")}
            if kind == "node":
                entry["Recipe"] = node_recipe(source, args.sources.parent, runtimes[kind], pool)
            elif kind == "python":
                entry["Recipe"] = python_recipe(source, args.sources.parent, runtimes[kind], pool)
            elif kind == "windows-zip":
                entry.update({key: source[key] for key in ("Recipe", "Url", "Sha256")})
            else:
                raise ValueError(f"Unsupported candidate kind: {kind}")
            candidate = {key: source[key] for key in ("Tool", "Arguments", "ExpectedText")}
            candidates.append({"Entry": entry, **candidate})
            print(f"PIN {entry['Id']} {entry['Version']}", flush=True)
    args.output.write_text(json.dumps(candidates, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{len(candidates)} candidates ready for isolated qualification.")


if __name__ == "__main__":
    main()
