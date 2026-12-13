"""Reject invalid or mismatched host evidence without starting CEF."""

import copy
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "eng/pinvoke"))
import shared_offscreen as checks


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        self.rows = [dict(rid=rid, backend=backend, os="test", commit="same",
                          apiHash=checks.VERSIONS["cef"]["distributions"][rid]["apiHash"],
                          tfm="net8.0-windows" if rid == "win-x64" else "net8.0",
                          observations={"count": 42}, sources=checks.source_hashes(), pageSha256=checks.text_hash(checks.PAGE),
                          upstreamCommit=checks.VERSIONS["upstreamCommit"], cefVersion=checks.VERSIONS["cef"]["version"],
                          apiVersion=checks.VERSIONS["cef"]["apiVersion"],
                          pixels={"full": [320, 240]}, pngSha256=[rid],
                          exitCode=0, forcedCleanup=False, remainingHelpers=0)
                     for rid, backend in sorted(checks.TARGETS)]

    def test_platform_differences(self):
        self.assertEqual("passed", checks.compare(self.rows)["status"])

    def test_missing_or_duplicate_report(self):
        for rows in (self.rows[1:], self.rows + self.rows[:1]):
            with self.assertRaises(ValueError):
                checks.compare(rows)

    def test_mismatch(self):
        for key, value in dict(commit="other", sources={}, observations={}, pixels={}, apiHash="wrong",
                               exitCode=1, forcedCleanup=True, remainingHelpers=1, unlisted=True).items():
            rows = copy.deepcopy(self.rows)
            rows[0][key] = value
            with self.subTest(field=key), self.assertRaises(ValueError):
                checks.compare(rows)

    def test_stale_inputs_even_when_backends_agree(self):
        for row in self.rows:
            row["pageSha256"] = "different"
        with self.assertRaisesRegex(ValueError, "inputs"):
            checks.compare(self.rows)

    def test_wrong_pixels_and_geometry(self):
        png = checks.REPO / "tests/Switch/evidence/win-x64/smoke-1/OffScreen/screenshot.png"
        with self.assertRaisesRegex(ValueError, "color differs"):
            checks.check_png(png, 320, 240, [(80, 120, bytes.fromhex("db3412"))])
        with self.assertRaisesRegex(ValueError, "layout"):
            checks.check_png(png, 64, 40, [])


if __name__ == "__main__":
    unittest.main()
