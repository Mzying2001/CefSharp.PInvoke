import copy
import unittest

from performance import BASELINE, LOOP, PROFILE, WARMUP, compare, machine, statistics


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


if __name__ == "__main__":
    unittest.main()
