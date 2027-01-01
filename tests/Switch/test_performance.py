import copy
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from host_verification import verify_performance
from performance import (COLD, EVIDENCE, LOOP, NATIVE_SHA256, WARMUP, compare, comparison_table, cycle_metrics,
                         statistics, summarize, wpf_series)
from verify_report import VERSIONS, read

BASELINE = read(EVIDENCE / "measurements.json")


class PerformanceTests(unittest.TestCase):
    def setUp(self):
        self.cold = BASELINE["cold"]
        self.samples = copy.deepcopy(BASELINE["loop"])

    def test_reproduce_official_baseline(self):
        actual = statistics(self.cold, self.samples, wpf=True)
        self.assertEqual(actual.keys(), BASELINE["results"].keys())
        for key in actual:
            self.assertAlmostEqual(actual[key], BASELINE["results"][key])

    def test_warmup_and_slope(self):
        for index, row in enumerate(self.samples):
            row["FirstPaintMs"] = 1000 if index < WARMUP else index + 1
            row["rssBytes"] = 1 if index < WARMUP else 10000 - 10 * index
        result = statistics(self.cold, self.samples, wpf=True)
        self.assertEqual(result["warmFirstPaintMsP95"], 96)
        self.assertEqual(result["warmRssSlopeBytesPerIteration"], -10)

    def test_reject_missing_and_duplicate_samples(self):
        for rows in (self.samples[:-1], self.samples[:1] * LOOP):
            with self.assertRaises(ValueError):
                statistics(self.cold, rows, wpf=True)

    def test_paired_changes(self):
        official = dict(cpu=80, wrappers=0, warmRssSlopeBytesPerIteration=10)
        for value in (0, -2):
            result = compare(official, dict(cpu=100, wrappers=1, warmRssSlopeBytesPerIteration=value))
            self.assertEqual(result["relativeChangePercent"], dict(cpu=25, wrappers=None, warmRssSlopeBytesPerIteration=None))
            self.assertEqual(result["delta"]["warmRssSlopeBytesPerIteration"], value - 10)
            self.assertIn("n/a", comparison_table("test", result))
        self.assertEqual(compare(dict(cpu=80), dict(cpu=40))["relativeChangePercent"]["cpu"], -50)
        negative = compare(dict(warmRssSlopeBytesPerIteration=-1), dict(warmRssSlopeBytesPerIteration=2))
        self.assertIsNone(negative["relativeChangePercent"]["warmRssSlopeBytesPerIteration"])

    def test_reject_unclosed_browser(self):
        self.samples[0]["OpenBrowsersAfterClose"] = 1
        with self.assertRaises(ValueError):
            statistics(self.cold, self.samples, wpf=True)


class RepeatabilityTests(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        switch = self.root / "switch"
        switch.mkdir()
        expected = dict(runtime=BASELINE["environment"]["dotnetRuntime"], cef={}, plugin="plugin", assemblies=[], javascript={}, dpi=BASELINE["dpi"], helperPath="helper")
        phases = ("official", "replacement")
        versions = dict(official=VERSIONS["officialVersion"], replacement="preview")
        report = dict(commit="abc", rid="win-x64", status="passed", officialVersion=versions["official"], packageVersion="preview",
                      apiHash=VERSIONS["cef"]["distributions"]["win-x64"]["apiHash"],
                      hosts={"Wpf": {phase: dict(browser=expected) for phase in phases}})
        (switch / "switch-report.json").write_text(json.dumps(report))
        for index in range(1, 4):
            for pos, phase in enumerate(phases):
                folder = self.root / f"pair-{index}" / phase
                folder.mkdir(parents=True)
                environment = dict(BASELINE["environment"], nativeSha256=NATIVE_SHA256, commit="abc", packageVersion=versions[phase],
                                   capturedUtc=f"2026-01-01T00:00:0{2*index+pos}Z")
                (folder / "environment.json").write_text(json.dumps(environment))
                for name in COLD + ["loop"]:
                    path = folder / name
                    path.mkdir()
                    samples = BASELINE["loop"] if name == "loop" else BASELINE["cold"][:1]
                    if phase == "replacement":
                        # Keep the positive control independent of the official process's resource costs.
                        samples = [dict(row, cpuMs=row["iteration"] * 30, rssBytes=1000000) for row in samples]
                    browser = dict(expected, shutdown=True, exitCode=0, samples=samples)
                    process = dict(pid=1, exitCode=0, forcedCleanup=False, remainingHelpers=[],
                                   observedHelpers=[dict(role="renderer", path="helper", parentPid=1)])
                    (path / "browser.json").write_text(json.dumps(browser))
                    (path / "processes.json").write_text(json.dumps(process))

    def test_reject_wrong_runtime(self):
        path = self.root / "pair-1/official/loop/browser.json"
        browser = json.loads(path.read_text())
        path.write_text(json.dumps(browser | {"runtime": "8.0.31"}))
        with self.assertRaises(ValueError):
            wpf_series(self.root, "abc")

    def test_reject_stale_native_binary(self):
        path = self.root / "pair-1/replacement/environment.json"
        env = json.loads(path.read_text())
        env["nativeSha256"] = "0" * 64
        path.write_text(json.dumps(env))
        with self.assertRaisesRegex(ValueError, "Mixed replacement"):
            wpf_series(self.root, "abc")

    def test_performance_differences_never_fail_series(self):
        for factor in (0.5, 10):
            for i in range(1, 4):
                for path in (self.root / f"pair-{i}/replacement").glob("*/browser.json"):
                    data = json.loads(path.read_text())
                    for row in data["samples"]:
                        row.update(FirstPaintMs=100 * factor * i, cpuMs=row["iteration"] * factor * 20,
                                   rssBytes=row["iteration"] * factor * 100000, liveBrowserWrappers=int(factor),
                                   allocatedBytes=row["iteration"] * factor * 100000)
                    path.write_text(json.dumps(data))
            result = wpf_series(self.root, "abc")
            self.assertTrue(result["passed"] and result["reportOnly"])
            self.assertEqual(result["mean"]["replacement"]["coldFirstPaintMsP95"], 200 * factor)
            for pair in result["pairs"]:
                self.assertTrue(pair["passed"] and pair["reportOnly"])
                self.assertFalse({"limits", "exceeded", "enforced"} & pair.keys())

    def test_missing_official_or_unclean_exit(self):
        path = self.root / "pair-1/official/cold-01/processes.json"
        original = json.loads(path.read_text())
        for change in (dict(exitCode=1), dict(forcedCleanup=True), dict(remainingHelpers=[1])):
            path.write_text(json.dumps(original | change))
            self.assertRaises(ValueError, wpf_series, self.root, "abc")
        path.unlink()
        self.assertRaises(FileNotFoundError, wpf_series, self.root, "abc")

    def test_reject_mixed_or_reused_evidence(self):
        path = self.root / "pair-3/replacement/environment.json"
        env = json.loads(path.read_text())
        for change in (dict(commit="other"), dict(packageVersion="other"), dict(capturedUtc="2026-01-01T00:00:03Z")):
            path.write_text(json.dumps(env | change))
            with self.assertRaises(ValueError):
                wpf_series(self.root, "abc")

    def test_environment_must_match_within_pair(self):
        for phase in ("official", "replacement"):
            path = self.root / f"pair-1/{phase}/environment.json"
            path.write_text(json.dumps(dict(json.loads(path.read_text()), build="other")))
            if phase == "official":
                self.assertRaisesRegex(ValueError, "machine or DPI", wpf_series, self.root, "abc")
        self.assertTrue(wpf_series(self.root, "abc")["passed"])


class StressTests(unittest.TestCase):
    def setUp(self):
        self.directory = TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.summary = dict(initialRoots=0, finalRoots=0, terminations=0, ownerThread=1, shutdownThread=1,
                            shutdownTimeout="timeout probe", completed=20, durationMs=600000)
        self.rows = [dict(number=n, firstPaintMs=10, navigationMs=5, elapsedMs=30000*n, rssBytes=1000,
                          cpuMs=20*n, allocatedBytes=100*n, heapBytes=300, roots=8, ProcessId=5,
                          browserId=n, scripts=16, pendingScripts=0, openBrowsers=0, navigationCanceled=True,
                          closeRace="canceled" if n % 2 else "promise-canceled") for n in range(1, 21)]

    def verify(self):
        (self.root / "cycles.json").write_text(json.dumps(self.summary))
        (self.root / "samples.jsonl").write_text("".join(json.dumps(row) + "\n" for row in self.rows))
        return cycle_metrics(self.root, dict(name="stress", cycles=self.summary), True)

    def test_complete(self):
        self.assertEqual(self.verify(), self.rows)

    def test_replay_archived_report(self):
        rid = "linux-x64"
        cases = []
        for name in ("repeated", "stress"):
            folder = self.root / name
            folder.mkdir()
            rows = self.rows if name == "stress" else [
                dict(self.rows[0], number=n, elapsedMs=n * 30) for n in range(1, LOOP + 1)]
            summary = dict(self.summary, completed=len(rows), samples=[] if name == "stress" else rows)
            (folder / "cycles.json").write_text(json.dumps(summary))
            (folder / "samples.jsonl").write_text("".join(json.dumps(row) + "\n" for row in rows))
            cases.append(dict(name=name, cycles=summary))
        for name in COLD:
            cases.append(dict(name=name, readiness=dict(browserId=1, ownerThread=1, rendererPid=2, firstPaintMs=50),
                              shutdown=dict(closedId=1, closes=1, shutdownThread=1, finalRoots=0,
                                            initialRoots=0, pendingScripts=0)))
        for case in cases:
            case.update(outcome="Passed", browserExitCode=0, forcedCleanup=False, remainingHelpers=0)
        report = dict(commit="abc", rid=rid, os="test", display="X11", upstreamCommit=VERSIONS["upstreamCommit"],
                      cefVersion=VERSIONS["cef"]["version"], cefApiHash=VERSIONS["cef"]["distributions"][rid]["apiHash"],
                      cases=cases)
        (self.root / "processes.json").write_text(json.dumps(report))
        metrics = summarize(self.root, rid, "abc")
        path = self.root / "performance.json"
        path.write_text(json.dumps(dict(metrics, status="passed")))
        self.assertEqual(verify_performance(self.root, rid, "abc", None), metrics)
        self.assertRaises(ValueError, verify_performance, self.root, rid, "wrong", None)
        path.write_text(json.dumps(dict(metrics, status="passed", coldStarts=19)))
        self.assertRaises(ValueError, verify_performance, self.root, rid, "abc", None)
        cases[0]["remainingHelpers"] = 1
        (self.root / "processes.json").write_text(json.dumps(report))
        self.assertRaises(ValueError, summarize, self.root, rid, "abc")

    def test_wow64_address_space(self):
        from performance import check_wow64_memory
        check_wow64_memory([dict(virtualBytes=800000000)])
        for row in ({}, dict(virtualBytes=0), dict(virtualBytes=2**32)):
            with self.assertRaises(ValueError):
                check_wow64_memory([row])

    def test_truncated_journal(self):
        self.rows.pop()
        self.assertRaises(ValueError, self.verify)

    def test_shutdown_and_duration(self):
        for field, value in dict(finalRoots=1, shutdownThread=2, durationMs=599999, terminations=1).items():
            with self.subTest(field=field):
                original = self.summary[field]
                self.summary[field] = value
                self.assertRaises(ValueError, self.verify)
                self.summary[field] = original

    def test_bad_sample(self):
        for field, value in dict(number=2, pendingScripts=1, openBrowsers=1, closeRace="closed",
                                 navigationCanceled=False, scripts=0, rssBytes=float("nan")).items():
            with self.subTest(field=field):
                original = self.rows[0][field]
                self.rows[0][field] = value
                self.assertRaises(ValueError, self.verify)
                self.rows[0][field] = original


if __name__ == "__main__":
    unittest.main()
