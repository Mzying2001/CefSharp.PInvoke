"""Replay host performance evidence without a browser or platform-specific tools."""

import json
import math
from statistics import linear_regression

from verify_report import FIXTURES, VERSIONS, read, require


EVIDENCE = FIXTURES / "evidence/win-x64"
PROFILE = read(EVIDENCE / "performance-thresholds.json")
BASELINE = read(EVIDENCE / "measurements.json")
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
    fields = ("build", "processor", "memoryBytes", "dotnetFrameworkRelease", "graphics", "nativeSha256")
    key = {name: environment[name] for name in fields}
    key["processor"] = sorted(cpu.strip() for cpu in key["processor"])
    key["graphics"] = sorted(key["graphics"], key=lambda gpu: gpu["Name"])
    key["dpi"] = dpi
    return key


def compare(official, replacement, current):
    reference = machine(BASELINE["environment"], BASELINE["dpi"])
    differences = [key for key in reference if reference[key] != current[key]]
    limits = PROFILE["limits"]
    exceeded = [key for key in replacement if replacement[key] > limits[key]]
    return dict(profile=PROFILE["profile"], environmentDifferences=differences, enforced=not differences,
                official=official, replacement=replacement,
                delta={key: replacement[key] - official[key] for key in official},
                limits={key: limits[key] for key in replacement}, exceeded=exceeded,
                passed=bool(differences) or not exceeded)


def wpf_comparison(root, commit):
    switch = read(root / "switch/switch-report.json")
    require(switch["commit"] == commit and switch["status"] == "passed" and
            switch["officialVersion"] == VERSIONS["officialVersion"] and
            switch["apiHash"] == VERSIONS["cef"]["distributions"]["win-x64"]["apiHash"],
            "Unverified Windows switch inputs")
    stats = {}
    machines = []
    for phase in ("official", "replacement"):
        expected = switch["hosts"]["Wpf"][phase]["browser"]
        env = read(root / phase / "environment.json")
        version = switch["officialVersion" if phase == "official" else "packageVersion"]
        require(env["commit"] == commit and env["packageVersion"] == version and
                env["nativeSha256"] == BASELINE["environment"]["nativeSha256"], f"Mixed {phase} measurements")
        machines.append(machine(env, expected["dpi"]))
        cold = []
        for name in COLD + ["loop"]:
            directory = root / phase / name
            browser = read(directory / "browser.json")
            processes = read(directory / "processes.json")
            require(browser["shutdown"] and browser["exitCode"] == processes["exitCode"] == 0 and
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
    return dict(packageVersion=switch["packageVersion"], **compare(stats["official"], stats["replacement"], machines[0]))
