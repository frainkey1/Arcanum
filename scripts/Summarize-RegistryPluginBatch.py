"""Join package screening and isolated startup outcomes without guessing missing results."""
import argparse
from collections import Counter
import json
from pathlib import Path
import re


STATUS = {"PASS": "tool-call-passed", "PROBE": "awaiting-tool-call",
          "FAIL": "sandbox-check-failed", "SKIP": "unsupported-on-host",
          "EXCLUDE": "outside-qualification-scope"}
LINE = re.compile(r"^(PASS|PROBE|FAIL|SKIP|EXCLUDE) (catalog-[a-z0-9-]+) ([^ \r\n:]+): (.*)$", re.M)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    args = parser.parse_args()
    directory = args.directory
    rows = json.loads((directory / "setup-results.json").read_text(encoding="utf-8"))
    outcomes = {row["Id"]: row for row in rows}
    if len(outcomes) != len(rows):
        parser.error("The setup report has duplicate candidate IDs.")
    for row in rows:
        row["Outcome"] = ("awaiting-sandbox-check" if row["Status"] == "prepared"
                          else "setup-timeout" if "timed out after" in row.get("Reason", "")
                          else row["Status"])

    for manifest in sorted(directory.glob("probes-*.json")):
        run = manifest.stem.removeprefix("probes-")
        tested = {item["Entry"]["Id"] for item in json.loads(manifest.read_text(encoding="utf-8"))}
        report_path = directory / f"report-{run}.txt"
        if not report_path.exists():
            continue
        report = report_path.read_text(encoding="utf-8-sig")
        finished = report.rstrip().endswith("Exit code: 0")
        seen = set()
        for status, identity, version, detail in LINE.findall(report):
            row = outcomes.get(identity)
            if identity not in tested or row is None or row["Version"] != version or identity in seen:
                parser.error(f"Report {run} does not match its probe manifest.")
            seen.add(identity)
            if row["Outcome"] == "tool-call-passed":
                continue
            row["Outcome"] = "awaiting-sandbox-retry" if status == "PASS" and not finished else STATUS[status]
            row["Detail"] = detail
        if not finished:
            for identity in tested - seen:
                if outcomes[identity]["Outcome"] != "tool-call-passed":
                    outcomes[identity]["Outcome"] = "awaiting-sandbox-retry"
        elif tested != seen:
            parser.error(f"Report {run} is missing candidate results.")

    summary = {"Candidates": len(rows), "Outcomes": dict(Counter(row["Outcome"] for row in rows)),
               "Results": sorted(rows, key=lambda row: row["Id"])}
    (directory / "batch-summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({key: value for key, value in summary.items() if key != "Results"}, indent=2))


if __name__ == "__main__":
    main()
