"""Verify signed desktop observations against unmodified interactive GUI reports."""

import argparse
from datetime import date
import hashlib
import json
from pathlib import Path
import re


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


VERSIONS = read(Path(__file__).resolve().parents[2] / "eng/pinvoke/versions.lock.json")


def verify_windows(report, dpi):
    require(report["exitCode"] == 0 and report["forcedCleanup"] is False and report["remainingHelpers"] == 0,
            "Unclean Windows exit")
    require(report["keyboard"]["textCursor"] is True, "Missing WPF text cursor")
    require(report["adapters"] and report["official"]["checks"] == report["replacement"]["checks"],
            "Missing adapter or different control geometry")
    for backend in ("official", "replacement"):
        gui = report[backend]
        require(gui["dpi"] == dpi, f"Unexpected {backend} scale")
        for key, width, height in (("resized", 256, 192), ("restored", 320, 240)):
            frame = gui["checks"][key]
            require((frame["PixelWidth"], frame["PixelHeight"]) == (width * dpi / 96, height * dpi / 96),
                    f"Incorrect WPF dimensions at {dpi} DPI")
        forms = gui["checks"]["winForms"]
        require(forms["closed"] is True and forms["input"] == "w" and
                (forms["Width"], forms["Height"]) == ((360, 270) if dpi == 144 else (320, 240)),
                "Unexpected WinForms size, input or shutdown")
        for host in ("wpfReview", "formsReview"):
            item = gui[host]
            require(item and item["initialDpi"] == item["finalDpi"] == dpi and (item["dx"] or item["dy"]),
                    f"Missing {backend} {host} movement at {dpi} DPI")
            require(item["composition"] is True and item["text"] == "测试" and
                    re.fullmatch(r"compositionstart,compositionend(,compositionstart,compositionend)*", item["events"]),
                    f"Missing {backend} {host} IME evidence")


def verify_mac(report):
    cases = {case["name"]: case for case in report["cases"]}
    require({"sandboxed", "scaled", "popup", "nested-loop", "tracking-loop", "desktop-drag"} <= cases.keys(),
            "Incomplete AppKit review")
    for case in report["cases"]:
        require(case["outcome"] == "Passed" and case["browserExitCode"] == 0 and case["forcedCleanup"] is False
                and case["shutdown"]["finalRoots"] == 0, "Unclean macOS exit")
    pump = cases["desktop-drag"]["readiness"]["messagePump"]
    require(pump["physicalDrag"] is True and pump["moves"] >= 2 and abs(pump["dx"]) + abs(pump["dy"]) >= 24
            and pump["responses"] >= 3 and pump["calls"] > 0, "Missing physical drag or live renderer")


def verify(path, commit):
    review = read(path)
    rid = review["rid"]
    require(rid in ("win-x64", "win-x86", "win-arm64", "osx-arm64") and re.fullmatch("[0-9a-f]{40}", commit)
            and review["commit"] == commit, "Unexpected desktop build")
    windows = rid.startswith("win-")
    for field in ("reviewer", "display", "ime") if windows else ("reviewer", "display"):
        require(isinstance(review[field], str) and review[field].strip(), f"Missing {field}")
    date.fromisoformat(review["date"])
    checks = ("candidatePlacement", "focus", "textCursor", "textAndGeometry", "repaint", "compositorAndGpu") if windows else ("drag",)
    results = {}
    for key in ("96", "144") if windows else ("appkit",):
        row = review["runs"][key]
        require(all(row[field] == "passed" for field in checks), f"Incomplete or failed review for {key}")
        source = path.parent / row["report"]
        report = read(source)
        require(report["interactive"] is True and report["rid"] == rid and report["commit"] == commit and
                report["upstreamCommit"] == VERSIONS["upstreamCommit"] and report["cefVersion"] == VERSIONS["cef"]["version"],
                f"Wrong build or noninteractive report for {key}")
        if windows:
            verify_windows(report, int(key))
        else:
            verify_mac(report)
        results[key] = dict(report=row["report"], os=report["os"], sha256=hashlib.sha256(source.read_bytes()).hexdigest())
    return dict(commit=commit, rid=rid, desktopReview="passed", review=review, evidence=results)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("review", type=Path)
    parser.add_argument("--commit", required=True)
    args = parser.parse_args()
    summary = verify(args.review, args.commit)
    output = args.review.with_suffix(".verified.json")
    output.write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(output)
