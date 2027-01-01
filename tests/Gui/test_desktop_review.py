"""Check the desktop review gates without opening a browser."""

import copy
import json
from pathlib import Path
import tempfile
import unittest

import desktop_review as checks


class DesktopReview(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "review.json"
        self.commit = "a" * 40
        self.review = checks.read(Path(__file__).with_name("win-x64.review.json"))
        self.review.update(commit=self.commit, date="2026-12-12", display="monitor", ime="Chinese", reviewer="test")
        for key, row in self.review["runs"].items():
            dpi = int(key)
            row.update(dict.fromkeys(row, "passed"), report=f"{key}.json")
            control = dict(initialDpi=dpi, finalDpi=dpi, dx=12, dy=0, composition=True,
                           text="测试", events="compositionstart,compositionend")
            geometry = dict(resized=dict(PixelWidth=256 * dpi // 96, PixelHeight=192 * dpi // 96),
                            restored=dict(PixelWidth=320 * dpi // 96, PixelHeight=240 * dpi // 96),
                            winForms=dict(Width=360 if dpi == 144 else 320, Height=270 if dpi == 144 else 240,
                                          closed=True, input="w"))
            gui = dict(checks=geometry, dpi=dpi, wpfReview=control, formsReview=control)
            self.report = dict(official=gui, replacement=copy.deepcopy(gui), adapters=["adapter"], keyboard=dict(textCursor=True),
                               exitCode=0,
                               remainingHelpers=0, forcedCleanup=False, interactive=True, rid="win-x64", os="Windows",
                               upstreamCommit=checks.VERSIONS["upstreamCommit"], commit=self.commit,
                               cefVersion=checks.VERSIONS["cef"]["version"])
            (self.path.parent / row["report"]).write_text(json.dumps(self.report))

    def verify(self):
        self.path.write_text(json.dumps(self.review))
        return checks.verify(self.path, self.commit)

    def test_windows_architecture_matches_reports(self):
        for rid in ("win-x86", "win-arm64"):
            self.review["rid"] = rid
            with self.assertRaises(ValueError):
                self.verify()
            for row in self.review["runs"].values():
                path = self.path.parent / row["report"]
                path.write_text(json.dumps(checks.read(path) | {"rid": rid}))
            self.assertEqual(self.verify()["rid"], rid)

    def test_both_scales(self):
        self.assertEqual(self.verify()["desktopReview"], "passed")
        self.review["runs"]["144"]["report"] = "96.json"
        with self.assertRaises(ValueError):
            self.verify()

    def test_missing_or_failed_signoff(self):
        for status in ("pending", "failed"):
            self.review["runs"]["96"]["focus"] = status
            with self.assertRaises(ValueError):
                self.verify()

    def test_rejects_bad_run(self):
        for field, value in (("commit", "b" * 40), ("interactive", False), ("exitCode", 1),
                             ("remainingHelpers", 1), ("forcedCleanup", True), ("keyboard", {"textCursor": False})):
            with self.subTest(field=field), self.assertRaises(ValueError):
                (self.path.parent / "144.json").write_text(json.dumps({**self.report, field: value}))
                self.verify()

    def test_missing_control(self):
        for backend in ("official", "replacement"):
            for field in ("wpfReview", "formsReview"):
                with self.subTest(backend=backend, field=field), self.assertRaises(ValueError):
                    report = copy.deepcopy(self.report)
                    report[backend][field] = None
                    checks.verify_windows(report, 144)

    def test_mac_requires_real_drag(self):
        pump = dict(physicalDrag=True, moves=2, dx=24, dy=0, calls=2, responses=3)
        cases = [dict(name=name, outcome="Passed", browserExitCode=0, forcedCleanup=False,
                      shutdown=dict(finalRoots=0)) for name in
                 ("sandboxed", "scaled", "popup", "nested-loop", "tracking-loop", "desktop-drag")]
        cases[-1]["readiness"] = dict(messagePump=pump)
        checks.verify_mac(dict(cases=cases))
        for field, value in (("physicalDrag", False), ("responses", 2), ("dx", 23), ("calls", 0)):
            with self.subTest(field=field), self.assertRaises(ValueError):
                cases[-1]["readiness"]["messagePump"] = {**pump, field: value}
                checks.verify_mac(dict(cases=cases))


if __name__ == "__main__":
    unittest.main()
