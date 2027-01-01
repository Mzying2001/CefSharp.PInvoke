"""Replay host performance evidence without a browser or platform-specific tools."""

from datetime import datetime
import json
import sys
from pathlib import Path
import math
import os
from statistics import linear_regression, mean

from verify_report import FIXTURES, LOCKED, NATIVE, VERSIONS, read, require


EVIDENCE = FIXTURES / "evidence/win-x64"
NATIVE_SHA256 = LOCKED[NATIVE]["ridAssets"]["win-x64"]["runtimes/win-x64/native/libcef.dll"]
PROFILE = read(EVIDENCE / "performance-profile.json")
COUNTS = PROFILE["repetitions"]
COLD = [f"cold-{n:02}" for n in range(1, COUNTS["coldProcesses"] + 1)]
WARMUP = COUNTS["loopWarmupIterations"]
LOOP = COUNTS["loopBrowsersPerProcess"]


def p95(values):
    return sorted(values)[math.ceil(len(values) * 0.95) - 1]


def slope(rows, field):
    return linear_regression(range(len(rows)), [row[field] for row in rows]).slope


def check_metrics(sample, fields):
    for field in fields:
        value = sample[field]
        require(type(value) in (int, float) and math.isfinite(value) and value >= 0, f"Invalid {field}")


def statistics(cold, samples, wpf=False):
    require(len(cold) == len(COLD) and len(samples) == LOOP, "Incomplete cold or repeated measurement")
    paint = "FirstPaintMs" if wpf else "firstPaintMs"
    for row in cold + samples:
        check_metrics(row, [paint])
        require(row[paint] > 0, "Missing paint")
    for index, row in enumerate(samples):
        require(row["iteration" if wpf else "number"] == index + 1, "Out-of-order samples")
        check_metrics(row, ["cpuMs", "rssBytes", "allocatedBytes"])
        require(row["rssBytes"] > 0 and (not index or all(row[k] >= samples[index - 1][k]
                for k in ("cpuMs", "allocatedBytes"))), "Invalid host counters")
    warm = samples[WARMUP:]
    result = dict(coldFirstPaintMsP95=p95([row[paint] for row in cold]),
                  warmFirstPaintMsP95=p95([row[paint] for row in warm]),
                  warmRssSlopeBytesPerIteration=slope(warm, "rssBytes"),
                  warmCpuMsPerIteration=(samples[-1]["cpuMs"] - samples[WARMUP - 1]["cpuMs"]) / len(warm),
                  warmAllocatedBytesPerIteration=(samples[-1]["allocatedBytes"] -
                                                  samples[WARMUP - 1]["allocatedBytes"]) / len(warm))
    if wpf:
        for row in cold + samples:
            check_metrics(row, ["liveBrowserWrappers", "NavigationMs"])
            require(row["OpenBrowsersAfterClose"] == 0, "Unclosed WPF browser")
        result["warmPeakLiveBrowserWrappers"] = max(row["liveBrowserWrappers"] for row in warm)
    return result


def machine(environment, dpi):
    fields = ("build", "processor", "memoryBytes", "dotnetSdk", "dotnetRuntime", "desktopRuntime", "graphics")
    key = {name: environment[name] for name in fields}
    key["processor"] = sorted(cpu.strip() for cpu in key["processor"])
    key["graphics"] = sorted(key["graphics"], key=lambda gpu: gpu["Name"])
    key["dpi"] = dpi
    return key


def compare(official, replacement):
    delta = {key: replacement[key] - value for key, value in official.items()}
    relative = {}
    for key, value in official.items():
        signed_slope = key == "warmRssSlopeBytesPerIteration" and min(value, replacement[key]) <= 0
        relative[key] = None if value == 0 or signed_slope else delta[key] / value * 100
    return dict(official=official, replacement=replacement, delta=delta, relativeChangePercent=relative)


METRIC_LABELS = {
    "coldFirstPaintMsP95": "Cold first paint P95 (ms)",
    "warmFirstPaintMsP95": "Warm first paint P95 (ms)",
    "warmRssSlopeBytesPerIteration": "RSS slope (bytes/cycle)",
    "warmCpuMsPerIteration": "CPU (ms/cycle)",
    "warmAllocatedBytesPerIteration": "Allocated (bytes/cycle)",
    "warmPeakLiveBrowserWrappers": "Peak live wrappers",
}


def comparison_table(title, comparison):
    lines = [f"### {title}", "", "| Metric | Official | P/Invoke | Delta | Change |",
             "| --- | ---: | ---: | ---: | ---: |"]
    for key, value in comparison["official"].items():
        percent = comparison["relativeChangePercent"][key]
        change = "n/a" if percent is None else f"{percent:+.2f}%"
        lines.append(f"| {METRIC_LABELS.get(key, key)} | {value:.2f} | {comparison['replacement'][key]:.2f} | "
                     f"{comparison['delta'][key]:+.2f} | {change} |")
    return "\n".join(lines)


def report_comparisons(result):
    if "pairs" in result:
        tables = [comparison_table(f"WPF pair {i}", pair) for i, pair in enumerate(result["pairs"], 1)]
        tables.append(comparison_table("WPF mean of paired metrics", result["mean"]))
    elif "wpf" in result:
        tables = [comparison_table("WPF paired measurements", result["wpf"])]
    else:
        return
    markdown = "\n\n".join(tables) + "\n"
    print(markdown)
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with Path(os.environ["GITHUB_STEP_SUMMARY"]).open("a", encoding="utf-8") as stream:
            stream.write(markdown)


def wpf_comparison(root, commit, switch=None):
    if switch is None:
        switch = read(root / "switch/switch-report.json")
    rid = switch["rid"]
    native = LOCKED[f"chromiumembeddedframework.runtime.{rid}"]["ridAssets"][rid]
    require(switch["commit"] == commit and switch["status"] == "passed" and
            switch["officialVersion"] == VERSIONS["officialVersion"] and
            switch["apiHash"] == VERSIONS["cef"]["distributions"][rid]["apiHash"],
            "Unverified Windows switch inputs")
    stats = {}
    machines = []
    for phase in ("official", "replacement"):
        expected = switch["hosts"]["Wpf"][phase]["browser"]
        env = read(root / phase / "environment.json")
        version = switch["officialVersion" if phase == "official" else "packageVersion"]
        require(env["commit"] == commit and env["packageVersion"] == version and
                env["nativeSha256"] == native[f"runtimes/{rid}/native/libcef.dll"], f"Mixed {phase} measurements")
        machines.append(machine(env, expected["dpi"]))
        cold = []
        for name in COLD + ["loop"]:
            directory = root / phase / name
            browser = read(directory / "browser.json")
            processes = read(directory / "processes.json")
            require(browser["runtime"] == env["dotnetRuntime"] and browser["shutdown"] and browser["exitCode"] == processes["exitCode"] == 0 and
                    not processes["forcedCleanup"] and not processes["remainingHelpers"] and
                    any(child["role"] == "renderer" and child["path"] == expected["helperPath"] and
                        child["parentPid"] == processes["pid"] for child in processes["observedHelpers"]),
                    f"Invalid {phase}/{name} process evidence")
            require(all(browser[k] == expected[k] for k in ("cef", "plugin", "assemblies", "javascript", "dpi", "helperPath")),
                    f"Changed WPF fixture or display in {phase}/{name}")
            if name == "loop":
                stats[phase] = statistics(cold, browser["samples"], wpf=True)
            else:
                sample, = browser["samples"]
                cold.append(sample)
    require(machines[0] == machines[1], "Windows machine or DPI changed between runs")
    return dict(packageVersion=switch["packageVersion"], profile=PROFILE["profile"], environment=machines[0],
                reportOnly=True, passed=True, **compare(**stats))


def wpf_series(root, commit):
    switch = read(root / "switch/switch-report.json")
    pairs = []
    previous = None
    for index in range(1, 4):
        directory = root / f"pair-{index}"
        for phase in ("official", "replacement"):
            env = read(directory / phase / "environment.json")
            captured = datetime.fromisoformat(env["capturedUtc"])
            require(previous is None or captured > previous, "Repeated or out-of-order WPF measurements")
            previous = captured
        pairs.append(wpf_comparison(directory, commit, switch))
    averages = {phase: {key: mean(pair[phase][key] for pair in pairs) for key in pairs[0][phase]}
                for phase in ("official", "replacement")}
    return dict(commit=commit, packageVersion=switch["packageVersion"], reportOnly=True, passed=True,
                pairs=pairs, mean=compare(**averages))


def cycle_metrics(directory, case, stress):
    summary = case["cycles"]
    name = case["name"]
    require(summary == read(directory / "cycles.json"), f"Inconsistent {name} summary")
    require(summary["initialRoots"] == summary["finalRoots"] == summary["terminations"] == 0 and
            summary["ownerThread"] == summary["shutdownThread"] and summary["shutdownTimeout"],
            f"Unclean {name} shutdown")
    with (directory / "samples.jsonl").open(encoding="utf-8") as source:
        rows = [json.loads(line) for line in source]
    require(len(rows) == summary["completed"] and len(rows) > WARMUP + 1, f"Incomplete {name} samples")
    if stress:
        require(summary["durationMs"] >= 600000 and rows[-1]["elapsedMs"] >= 599000 and rows[-1]["elapsedMs"] <= summary["durationMs"],
                "Short or truncated stress run")
    else:
        require(len(rows) == LOOP and rows == summary["samples"], "Inconsistent repeated samples")
    for number, row in enumerate(rows, 1):
        check_metrics(row, ["firstPaintMs", "navigationMs", "elapsedMs", "rssBytes", "cpuMs", "allocatedBytes",
                            "heapBytes", "roots", "ProcessId", "browserId"])
        require(row["number"] == number and row["pendingScripts"] == row["openBrowsers"] == 0 and
                min(row[k] for k in ("firstPaintMs", "navigationMs", "rssBytes", "ProcessId", "browserId")) > 0,
                f"Invalid {name} sample {number}")
        if number > 1:
            previous = rows[number - 2]
            require(row["elapsedMs"] > previous["elapsedMs"] and row["cpuMs"] >= previous["cpuMs"] and
                    row["allocatedBytes"] >= previous["allocatedBytes"], f"Invalid {name} counters {number}")
        if stress:
            race = ("canceled", "captured-before-close") if number % 2 else ("promise-canceled",)
            require(row["scripts"] == 16 and row["navigationCanceled"] and row["closeRace"] in race,
                    f"Missing script or race evidence at {number}")
    return rows


def check_wow64_memory(rows):
    require(all(0 < row.get("virtualBytes", 0) < 2**32 for row in rows),
            "Invalid WOW64 virtual memory sample")


def summarize(root, rid, commit):
    report = read(root / "processes.json")
    cef = VERSIONS["cef"]
    require(report["commit"] == commit and report["rid"] == rid and report["os"] and
            report["upstreamCommit"] == VERSIONS["upstreamCommit"] and report["cefVersion"] == cef["version"] and
            report["cefApiHash"] == cef["distributions"][rid]["apiHash"], "Mixed performance inputs")
    cases = {case["name"]: case for case in report["cases"]}
    require(len(cases) == len(report["cases"]) and set(cases) == set(COLD + ["stress", "repeated"]),
            "Incomplete stability coverage")
    for name, case in cases.items():
        require(case["outcome"] == "Passed" and case["browserExitCode"] == 0 and not case["forcedCleanup"] and
                case["remainingHelpers"] == 0, f"Unclean {name} exit")
    cold = []
    for name in COLD:
        ready, closed = cases[name]["readiness"], cases[name]["shutdown"]
        require(ready["rendererPid"] > 0 and ready["browserId"] == closed["closedId"] and closed["closes"] == 1 and
                closed["initialRoots"] == closed["finalRoots"] == closed["pendingScripts"] == 0 and
                ready["ownerThread"] == closed["shutdownThread"], f"Invalid {name} shutdown")
        cold.append(ready)
    repeated = cycle_metrics(root / "repeated", cases["repeated"], False)
    stress = cycle_metrics(root / "stress", cases["stress"], True)
    if rid == "win-x86":
        require(cases["stress"]["cycles"].get("minimumCycleMs") == 400 and
                cases["repeated"]["cycles"].get("minimumCycleMs") == 0 and
                all(row["milliseconds"] >= 400 for row in stress),
                "Expected paced WOW64 stress and unpaced repeated lifecycle")
        check_wow64_memory(stress)
    warm = stress[WARMUP:]
    result = dict(rid=rid, commit=commit, os=report["os"], display=report["display"],
                  upstreamCommit=report["upstreamCommit"], cefVersion=report["cefVersion"],
                  cefApiHash=report["cefApiHash"], coldStarts=len(cold), cycles=len(repeated),
                  warmupIterations=WARMUP, lifecycle=statistics(cold, repeated),
                  stress=dict(durationMs=cases["stress"]["cycles"]["durationMs"], cycles=len(stress),
                              scripts=sum(row["scripts"] for row in stress),
                              peakRoots=max(row["roots"] for row in warm),
                              finalRoots=cases["stress"]["cycles"]["finalRoots"],
                              firstPaintMsP95=p95([row["firstPaintMs"] for row in warm]),
                              navigationMsP95=p95([row["navigationMs"] for row in warm]),
                              rssSlopeBytesPerIteration=slope(warm, "rssBytes"),
                              heapSlopeBytesPerIteration=slope(warm, "heapBytes"),
                              cpuMsPerIteration=(stress[-1]["cpuMs"] - stress[WARMUP - 1]["cpuMs"]) / len(warm),
                              allocatedBytesPerIteration=(stress[-1]["allocatedBytes"] -
                                                          stress[WARMUP - 1]["allocatedBytes"]) / len(warm)))
    if rid.startswith("win-"):
        result["wpf"] = wpf_comparison(root / "wpf", commit)
        if rid == "win-x86":
            result["stress"].update(minimumCycleMs=400, peakVirtualBytes=max(r["virtualBytes"] for r in stress))
    return result


if __name__ == "__main__":
    directory = Path(sys.argv[1])
    output = directory / "performance.json"
    result = dict(status="failed")
    try:
        if sys.argv[2] == "--wpf-series":
            result.update(wpf_series(directory, sys.argv[3]))
        else:
            result.update(summarize(directory, sys.argv[2], sys.argv[3]))
        report_comparisons(result)
        result["status"] = "passed"
    except Exception as error:
        result["error"] = str(error)
        raise
    finally:
        output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
        print(f"Performance report: {output}")
