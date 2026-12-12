"""Join the verified Switch, shared browser and desktop results from one workflow checkout."""

import argparse
import json
from pathlib import Path
import sys

from verify_report import INPUTS, PHASES, PLUGIN, PROJECTS, VERSIONS, read, require

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Gui"))
import automated_drag

PLUGIN_SOURCE = f"OfficialFixture/{PLUGIN}"


def summarize(root, commit, require_drag=False):
    shared = read(root / "shared-comparison.json")
    require(shared["status"] == "passed" and shared["commit"] == commit, "Unexpected shared comparison")
    result = dict(commit=commit, upstreamCommit=VERSIONS["upstreamCommit"], officialVersion=VERSIONS["officialVersion"],
                  cefVersion=VERSIONS["cef"]["version"], apiVersion=VERSIONS["cef"]["apiVersion"],
                  shared="shared-comparison.json", desktopReview="pending", windows=[], gui={})
    for host in PROJECTS:
        path, = (root / f"switch-win-x64-{host}").rglob("switch-report.json")
        report = read(path)
        require(report["commit"] == commit and report["status"] == "passed" and
                report["officialVersion"] == result["officialVersion"] and report["rid"] == "win-x64" and
                report["tfm"] == "net462", f"Unverified Switch report for {host}")
        require(result.setdefault("packageVersion", report["packageVersion"]) == report["packageVersion"],
                "Mixed replacement versions")
        phases = report["hosts"][host]
        require(tuple(phases) == PHASES, f"Incomplete round trip for {host}")
        for stage in phases.values():
            sources = stage["sourceSha256"]
            require(sources[PLUGIN_SOURCE] == INPUTS[PLUGIN_SOURCE] and all(
                digest == INPUTS[name] for name, digest in sources.items()
                if name.endswith((".cs", ".html", ".xaml", ".config"))), f"Changed consumer inputs for {host}")
            process = stage["processes"]
            require(process["exitCode"] == 0 and not process["forcedCleanup"] and not process["remainingHelpers"],
                    f"Unclean exit for {host}")
        comparison = report["comparisons"][host]
        require(comparison["rollback"] == "passed" and comparison["plugin"] == "frozen" and
                comparison["consumer"] == "rebuilt", f"Missing plugin or rollback evidence for {host}")
        result["windows"].append(dict(host=host, rid=report["rid"], tfm=report["tfm"], phases=list(phases),
                                      pluginSha256=INPUTS[PLUGIN_SOURCE], withoutRecompilation="out-of-scope",
                                      report=path.relative_to(root).as_posix(), **comparison))
    for rid in ("win-x64", "linux-x64", "osx-arm64"):
        folder = "shared-offscreen-win-x64" if rid == "win-x64" else f"browser-lifecycle-{rid}"
        path, = (root / folder).rglob("gui.json")
        report = read(path)
        require(report["rid"] == rid and report["commit"] == commit, f"Mixed GUI evidence for {rid}")
        if rid == "win-x64":
            require(report["exitCode"] == 0 and not report["forcedCleanup"] and not report["remainingHelpers"]
                    and report["official"]["checks"] == report["replacement"]["checks"], "Windows control difference")
            cases = list(report["replacement"]["checks"])
        else:
            cases = [case["name"] for case in report["cases"]]
            expected = ({"dedicated-helper", "scale-two", "popup"} if rid == "linux-x64" else
                        {"sandboxed", "scaled", "popup", "nested-loop", "tracking-loop"})
            require(expected <= set(cases) and all(case["outcome"] == "Passed" and not case["forcedCleanup"]
                                                   for case in report["cases"]), f"Incomplete GUI coverage for {rid}")
        result["gui"][rid] = dict(cases=cases, report=path.relative_to(root).as_posix())
        if rid == "osx-arm64" and (require_drag or "automated-drag" in cases):
            drag = automated_drag.verify(path, commit)
            require(drag == read(path.with_name("drag.verified.json")), "AppKit evidence changed after verification")
            result["gui"][rid]["automatedDrag"] = drag
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("commit")
    parser.add_argument("--require-drag", action="store_true")
    args = parser.parse_args()
    directory = args.directory
    summary = summarize(directory, args.commit, args.require_drag)
    (directory / "host-verification.json").write_text(json.dumps(summary, indent=2) + "\n")
