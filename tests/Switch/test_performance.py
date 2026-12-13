import copy
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from performance import BASELINE, LOOP, PROFILE, WARMUP, compare, cycle_metrics, machine, statistics


class PerformanceTests(unittest.TestCase):
    def setUp(self):
        self.cold = BASELINE["cold"]
        self.samples = copy.deepcopy(BASELINE["loop"])
        self.machine = machine(BASELINE["environment"], BASELINE["dpi"])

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

    def test_threshold_inclusive(self):
        limits = {key: PROFILE["limits"][key] for key in BASELINE["results"]}
        self.assertTrue(compare(limits, limits, self.machine)["passed"])
        for key in limits:
            result = compare(limits, {**limits, key: limits[key] + 1}, self.machine)
            self.assertFalse(result["passed"])
            self.assertEqual(result["exceeded"], [key])

    def test_other_desktop_is_diagnostic(self):
        other = dict(self.machine, dpi={"ScaleX": 2, "ScaleY": 2})
        result = compare(BASELINE["results"], dict(BASELINE["results"], coldFirstPaintMsP95=900), other)
        self.assertFalse(result["enforced"])
        self.assertTrue(result["passed"])
        self.assertEqual(result["environmentDifferences"], ["dpi"])

    def test_reject_unclosed_browser(self):
        self.samples[0]["OpenBrowsersAfterClose"] = 1
        with self.assertRaises(ValueError):
            statistics(self.cold, self.samples, wpf=True)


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
