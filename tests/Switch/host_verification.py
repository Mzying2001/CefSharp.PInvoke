"""Join the verified Switch, shared browser and desktop results from one workflow checkout."""

import argparse
import json
from pathlib import Path
import sys

import performance
from verify_report import INPUTS, PHASES, PLUGIN, PROJECTS, VERSIONS, read, require

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Gui"))
import automated_drag

PLUGIN_SOURCE = f"OfficialFixture/{PLUGIN}"


RIDS = tuple(VERSIONS["cef"]["distributions"])
WINDOWS = tuple(rid for rid in RIDS if rid.startswith("win-"))


def verify_stability(report, rid, commit):
    require(report["rid"] == rid and report["commit"] == commit, f"Mixed stability evidence for {rid}")
    cases = report["cases"]
    expected = {"repeated"} | {f"cold-{n:02}" for n in range(1, 21)}
    # Older runs predate the sandbox contract cases. Accept the entire pair or neither.
    contracts = {"win": {"custom-scheme", "script-lifecycle"},
                 "linux": {"custom-scheme", "headless"}}.get(rid.split("-")[0], set())
    if any(case["name"] in contracts for case in cases):
        expected.update(contracts)
    require(len(cases) == len(expected) and {case["name"] for case in cases} == expected,
            f"Incomplete stability coverage for {rid}")
    for case in cases:
        require(case["outcome"] == "Passed" and case["browserExitCode"] == 0 and not case["forcedCleanup"]
                and not case.get("remainingHelpers"), f"Unclean {rid} stability case: {case['name']}")
    cycles = next(case["cycles"] for case in cases if case["name"] == "repeated")
    require(len(cycles["samples"]) == 100 and cycles["finalRoots"] == 0 and
            cycles["ownerThread"] == cycles["shutdownThread"] and cycles["shutdownTimeout"],
            f"Invalid cycle count or shutdown for {rid}")
    return dict(coldStarts=sum(case["name"].startswith("cold-") for case in cases), cycles=len(cycles["samples"]))


def verify_performance(directory, rid, commit, package_version):
    result = performance.summarize(directory, rid, commit)
    require(read(directory / "performance.json") == dict(result, status="passed"),
            f"Changed performance evidence for {rid}")
    if rid in WINDOWS:
        require(result["wpf"]["packageVersion"] == package_version,
                "Mismatched Windows performance package")
    return result


def verify_shared(root, commit):
    expected = [(r, mode) for r in WINDOWS for mode in ("official", "replacement")] + [(rid, "console") for rid in RIDS]
    hashes = set()
    for path in (root / "shared-comparison.json", root / "package-comparison/shared-comparison.json"):
        report = read(path)
        runs = report["runs"]
        require(report["status"] == "passed" and report["commit"] == commit
                and sorted((r["rid"], r["backend"]) for r in runs) == sorted(expected)
                and all(r["commit"] == commit for r in runs), f"Incomplete shared comparison {path}")
        hashes.update(r["images"]["business"] for r in runs)
    require(len(hashes) == 1, "Mixed shared business assemblies")
    return hashes.pop()


def summarize(root, commit, require_drag=False, require_stability=False, require_performance=False):
    business = verify_shared(root, commit)
    result = dict(commit=commit, upstreamCommit=VERSIONS["upstreamCommit"], officialVersion=VERSIONS["officialVersion"],
                  cefVersion=VERSIONS["cef"]["version"], apiVersion=VERSIONS["cef"]["apiVersion"],
                  shared="shared-comparison.json", businessSha256=business, desktopReview="pending", windows=[], gui={})
    for rid, host in ((rid, host) for rid in WINDOWS for host in PROJECTS):
        path, = (root / f"switch-{rid}-{host}").rglob("switch-report.json")
        report = read(path)
        require(report["commit"] == commit and report["status"] == "passed" and
                report["officialVersion"] == result["officialVersion"] and report["rid"] == rid and
                report["tfm"] == "net8.0-windows", f"Unverified Switch report for {host}")
        require(result.setdefault("packageVersion", report["packageVersion"]) == report["packageVersion"],
                "Mixed replacement versions")
        require(result.setdefault("windowsPackages", report["packages"]) == report["packages"],
                "Mixed Windows package contents")
        phases = report["hosts"][host]
        require(tuple(phases) == PHASES, f"Incomplete round trip for {host}")
        plugin = INPUTS[PLUGIN_SOURCE] if rid == "win-x64" else report["pluginSha256"]
        for stage in phases.values():
            sources = stage["sourceSha256"]
            require(sources[PLUGIN_SOURCE] == plugin and all(
                digest == INPUTS[name] for name, digest in sources.items()
                if name.endswith((".cs", ".html", ".xaml", ".config"))), f"Changed consumer inputs for {host}")
            process = stage["processes"]
            require(process["exitCode"] == 0 and not process["forcedCleanup"] and not process["remainingHelpers"],
                    f"Unclean exit for {host}")
        comparison = report["comparisons"][host]
        require(comparison["rollback"] == "passed" and comparison["plugin"] == ("frozen" if rid == "win-x64" else "rebuilt-" + rid) and
                comparison["consumer"] == "rebuilt", f"Missing plugin or rollback evidence for {host}")
        result["windows"].append(dict(host=host, rid=report["rid"], tfm=report["tfm"], phases=list(phases),
                                      pluginSha256=plugin, withoutRecompilation="out-of-scope",
                                      report=path.relative_to(root).as_posix(), **comparison))
    for rid in RIDS:
        if require_stability or require_performance:
            folder = root / f"stability-{rid}"
            reports = list(folder.rglob("performance.json"))
            if require_performance or reports:
                path, = reports
                metrics = verify_performance(path.parent, rid, commit, result["packageVersion"])
            else:
                path, = folder.rglob("processes.json")
                metrics = verify_stability(read(path), rid, commit)
            result.setdefault("stability", {})[rid] = dict(**metrics, report=path.relative_to(root).as_posix())
        folder = f"gui-{rid}"
        path, = (root / folder).rglob("gui.json")
        report = read(path)
        require(report["rid"] == rid and report["commit"] == commit, f"Mixed GUI evidence for {rid}")
        if rid in WINDOWS:
            require(report["packageVersion"] == result["packageVersion"] and report["exitCode"] == 0 and not report["forcedCleanup"] and not report["remainingHelpers"]
                    and report["official"]["checks"] == report["replacement"]["checks"], "Windows control difference")
            cases = list(report["replacement"]["checks"])
        else:
            cases = [case["name"] for case in report["cases"]]
            expected = ({"dedicated-helper", "scale-two", "popup"} if rid.startswith("linux-") else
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
    parser.add_argument("--require-stability", action="store_true")
    parser.add_argument("--require-performance", action="store_true")
    args = parser.parse_args()
    directory = args.directory
    summary = summarize(directory, args.commit, args.require_drag, args.require_stability, args.require_performance)
    (directory / "host-verification.json").write_text(json.dumps(summary, indent=2) + "\n")
