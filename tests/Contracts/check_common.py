"""Compare Common metadata and type loading across all target processes."""
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
RIDS = set(json.loads((ROOT / "eng/pinvoke/versions.lock.json").read_text())["cef"]["distributions"])


def verify(commit, paths):
    versions = json.loads((ROOT / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
    common = next(p for p in versions["packages"] if p["id"] == "CefSharp.Common.NETCore")
    reference = None
    seen = set()
    for path in paths:
        report = json.loads(path.read_text(encoding="utf-8-sig"))
        rid = report["rid"]
        if rid in seen or rid not in RIDS or report["commit"] != commit:
            raise ValueError(f"Unexpected or repeated host or commit: {path}")
        seen.add(rid)
        if (report["runtimeLoaded"] or report["version"] != common["version"] or
                report["tfm"] != "net8.0" or report["framework"] != ".NET 8.0.34" or
                report["architecture"].lower() != rid.split("-")[1]):
            raise ValueError(f"Unexpected Runtime or platform: {path}")
        components = report["components"]
        if len(components) != 2:
            raise ValueError(f"Missing assembly: {path}")
        for item, name in zip(components, ("CefSharp", "CefSharp.Core")):
            source = rid if rid.startswith("win-") else "win-x64"
            member = f"runtimes/{source}/lib/net6.0/{name}.dll"
            if (item["sha256"] != common["ridAssets"][source][member] or item["failures"] or
                    not item["reuseCandidate"] or item["loaded"] <= 0 or "ILOnly" not in item["corFlags"]):
                raise ValueError(f"Unverified {member} on {rid}")
        if reference is not None and reference != components:
            raise ValueError(f"Investigate Common differences on {rid}")
        reference = components
    if seen != RIDS:
        raise ValueError(f"Missing hosts: {sorted(RIDS - seen)}")
    print(f"Common static and type-load checks agree at {commit} on {sorted(seen)}")


if __name__ == "__main__":
    verify(sys.argv[1], [Path(path) for path in sys.argv[2:]])
