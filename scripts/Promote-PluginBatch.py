"""Merge a completed sandbox qualification batch into the Arcanum One-click catalog."""
import argparse
from collections import Counter
import json
from pathlib import Path
import re
import tempfile


def normalized(value):
    if isinstance(value, dict):
        return {key: normalized(item) for key, item in value.items()
                if item is not None and not (key == "RequiresX64V3" and item is False)}
    if isinstance(value, list):
        return [normalized(item) for item in value]
    return value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("qualified", type=Path)
    parser.add_argument("report", type=Path)
    parser.add_argument("catalog", type=Path)
    args = parser.parse_args()
    report = args.report.read_text(encoding="utf-8", errors="strict")
    if not report.rstrip().endswith("Exit code: 0"):
        parser.error("The Windows qualification batch did not complete successfully.")
    expected = {item["Entry"]["Id"]: item["Entry"]
                for item in json.loads(args.manifest.read_text(encoding="utf-8"))}
    proved = set(re.findall(r"^PASS (catalog-[a-z0-9-]+) ([^\s:]+):", report, re.M))
    qualified = json.loads(args.qualified.read_text(encoding="utf-8"))
    approved = {item["Id"]: item for item in qualified}
    if len(approved) != len(qualified) or {(item["Id"], item["Version"]) for item in qualified} != proved:
        parser.error("The qualified recipes do not match the passing results.")
    for key, entry in approved.items():
        if key not in expected or normalized(entry) != normalized(expected[key]):
            parser.error(f"{key} differs from the recipe presented to the sandbox.")
    entries = json.loads(args.catalog.read_text(encoding="utf-8"))
    merged = {entry["Id"]: entry for entry in entries}
    for key in approved:
        merged[key] = expected[key]
    with tempfile.NamedTemporaryFile("w", encoding="utf-8", dir=args.catalog.parent, delete=False) as output:
        pending = Path(output.name)
        output.write(json.dumps(list(merged.values()), ensure_ascii=False, indent=2) + "\n")
    try:
        pending.replace(args.catalog)
    finally:
        pending.unlink(missing_ok=True)
    print(f"Promoted {len(approved)} verified recipes of {len(expected)} tested candidates.")
    print(dict(Counter(item["Category"] for item in merged.values())))


if __name__ == "__main__":
    main()
