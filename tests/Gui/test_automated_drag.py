"""Exercise the automated AppKit evidence gate without a desktop."""

import copy
import json
from pathlib import Path
import tempfile
import unittest

import automated_drag as checks
import desktop_review


class AutomatedDrag(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "gui.json"
        self.directory = self.path.parent / "automated-drag"
        self.directory.mkdir()
        self.commit = "a" * 40
        self.window = dict(window=3, pid=200, scale=2, x=50, y=40)
        self.pointer = dict(window=3, pressed=0.15, released=0.3)
        self.driver = dict(window=3, pid=200, desktopSession=True, inputSource="coregraphics",
                           focus=[dict(type=k, time=i / 10, x=50, y=100) for i, k in enumerate((5, 1, 2))],
                           screenshots=dict.fromkeys(("before", "dragging", "after"), "permission unavailable"),
                           events=[dict(time=t, type=kind, x=x, y=40) for t, kind, x in
                                   [(0, 5, 50), (1, 1, 50), (1.1, 6, 54), (2.9, 6, 80), (3, 2, 80)]])

        events = self.driver["events"]
        for previous, current in zip(events, events[1:]):
            current.update(number=8, deltaX=current["x"] - previous["x"])

        def point(t, n):
            return dict(time=t, moves=n, down=t < 3, dx=n * 10, dy=0, scale=2, work=2 * n)

        self.samples = [dict(before=point(t, n), after=point(t + 0.1, n), value=42)
                        for n, t in enumerate((1.2, 2.0, 2.8), 1)]
        self.samples.append(dict(before=point(3.2, 3)))
        self.pump = dict(automatedDrag=True, physicalDrag=False, released=True, moves=3, dx=30, dy=0,
                         scale=2, responses=3, calls=4, duration=1.7)
        cases = [dict(name=name, outcome="Passed", browserExitCode=0, forcedCleanup=False,
                      shutdown=dict(finalRoots=0, pendingScripts=0)) for name in
                 ("sandboxed", "scaled", "popup", "nested-loop", "tracking-loop", "automated-drag")]
        self.drag = cases[-1]
        self.drag.update(inputStartup=[], browserPid=200, remainingHelpers=0, readiness=dict(processId=200, messagePump=self.pump))
        self.report = dict(cases=cases, rid="osx-arm64", os="macOS", interactive=False, commit=self.commit,
                           upstreamCommit=checks.VERSIONS["upstreamCommit"], cefVersion=checks.VERSIONS["cef"]["version"],
                           cefApiHash=checks.VERSIONS["cef"]["distributions"]["osx-arm64"]["apiHash"])

    def verify(self):
        self.path.write_text(json.dumps(self.report))
        for name, data in (("window", self.window), ("pointer", self.pointer),
                           ("automation", self.driver), ("events", self.samples)):
            (self.directory / f"{name}.json").write_text(json.dumps(data))
        return checks.verify(self.path, self.commit)

    def test_automated_only(self):
        result = self.verify()
        self.assertEqual(result["status"], "passed")
        self.assertEqual(len(result["sha256"]), 5)
        with self.assertRaises(ValueError):
            desktop_review.verify_mac(self.report)
        self.report["cases"].pop()
        with self.assertRaises(ValueError):
            self.verify()

    def test_requires_identity_and_clean_exit(self):
        for obj, key, bad in ((self.report, "commit", "b" * 40), (self.report, "interactive", True),
                              (self.pointer, "released", 1.8), (self.pointer, "window", 5),
                              (self.driver, "desktopSession", False), (self.driver, "inputSource", "manual"),
                              (self.driver, "pid", 201), (self.window, "window", 4),
                              (self.pump, "physicalDrag", True), (self.pump, "automatedDrag", False),
                              (self.drag, "forcedCleanup", True), (self.drag, "remainingHelpers", 1),
                              (self.drag["shutdown"], "pendingScripts", 1), (self.drag["shutdown"], "finalRoots", 2)):
            with self.subTest(field=key):
                old, obj[key] = obj[key], bad
                with self.assertRaises(ValueError):
                    self.verify()
                obj[key] = old
        self.driver["screenshots"]["before"] = "captured"
        with self.assertRaises(FileNotFoundError):
            self.verify()

    def test_rejects_invalid_samples(self):
        for index, phase, key, bad in ((2, "after", "time", 3.1), (2, "after", "dx", 23),
                                       (1, "before", "down", False), (3, "before", "down", True),
                                       (0, "before", "moves", 0), (1, "after", "work", 1)):
            with self.subTest(index=index, key=key), self.assertRaises(ValueError):
                samples = copy.deepcopy(self.samples)
                samples[index][phase][key] = bad
                checks.verify_timeline(self.window, self.driver, samples, self.pump)
        self.samples[1]["value"] = 41
        with self.assertRaises(ValueError):
            self.verify()

    def test_rejects_invalid_gestures(self):
        for index, key, bad in ((2, "type", 2), (1, "x", 10), (4, "x", 60), (4, "time", 2.3),
                                (3, "deltaX", 0), (4, "number", 9)):
            with self.subTest(index=index, key=key), self.assertRaises(ValueError):
                driver = copy.deepcopy(self.driver)
                driver["events"][index][key] = bad
                checks.verify_timeline(self.window, driver, self.samples, self.pump)
        self.samples.pop(1)
        self.pump["responses"] = 2
        with self.assertRaises(ValueError):
            self.verify()

    def test_startup_cannot_hide_a_drag_or_bad_exit(self):
        folder = self.directory.parent / "input-startup-1"
        folder.mkdir()
        clicks = self.driver["focus"] * 2
        (folder / "window.json").write_text(json.dumps(self.window))
        (folder / "undelivered.json").write_text(json.dumps(clicks))
        startup = dict(self.drag, name=folder.name, outcome="InputUnavailable",
                       readiness=dict(messagePump=dict(inputReady=False, automatedDrag=False, physicalDrag=False)))
        del startup["inputStartup"]
        self.drag["inputStartup"].append(startup)
        self.assertEqual(self.verify()["inputLaunches"], 2)
        startup["forcedCleanup"] = True
        with self.assertRaises(ValueError):
            self.verify()
        startup["forcedCleanup"] = False
        clicks[1]["type"] = 6
        (folder / "undelivered.json").write_text(json.dumps(clicks))
        with self.assertRaises(ValueError):
            self.verify()

    def test_rejects_cursor_only_motion(self):
        for sample in self.samples:
            for key in ("before", "after"):
                if key in sample:
                    sample[key].update(dx=0, moves=0)
        self.pump.update(dx=0, moves=0)
        with self.assertRaises(ValueError):
            self.verify()

    def test_rejects_short_observation_or_missing_trace(self):
        self.samples[0]["before"]["time"] = 1.6
        self.samples[0]["after"]["time"] = 1.7
        self.pump["duration"] = 1.3
        with self.assertRaises(ValueError):
            self.verify()
        (self.directory / "events.json").unlink()
        with self.assertRaises(FileNotFoundError):
            checks.verify(self.path, self.commit)

    def test_rejects_stalled_pump(self):
        for pair in self.samples:
            for key in ("before", "after"):
                if key in pair:
                    pair[key]["work"] = 7
        self.pump["calls"] = 0
        with self.assertRaises(ValueError):
            self.verify()


if __name__ == "__main__":
    unittest.main()
