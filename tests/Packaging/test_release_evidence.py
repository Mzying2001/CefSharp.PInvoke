"""Check that the packaged comparison cannot be replaced by the managed GUI run."""

import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
from release_evidence import packaged_controls


class PackagedControlsTests(unittest.TestCase):
    def test_requires_matching_release_renderer_and_comparison(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            results = root / "switch-win-x64-Wpf" / "controls" / "run" / "results"
            results.mkdir(parents=True)
            gui = dict(commit="sha", packageVersion="version", renderer="WindowsControls.exe", exitCode=0,
                       remainingHelpers=0, forcedCleanup=False, official={"checks": ["paint"]},
                       replacement={"checks": ["paint"]})
            path = results / "gui.json"
            contracts = results / "contracts.json"
            contracts.write_text(json.dumps(dict(commit="sha", passed=True)))
            path.write_text(json.dumps(gui))
            self.assertEqual(packaged_controls(root, "sha", "version"), path)
            for change in (dict(renderer="Backend.Subprocess.exe"), dict(remainingHelpers=1), dict(commit="other"),
                           dict(packageVersion="other"), dict(replacement={"checks": []})):
                with self.subTest(change=change), self.assertRaises(ValueError):
                    path.write_text(json.dumps(gui | change))
                    packaged_controls(root, "sha", "version")
            path.write_text(json.dumps(gui))
            contracts.write_text(json.dumps(dict(commit="sha", passed=False)))
            with self.assertRaises(ValueError):
                packaged_controls(root, "sha", "version")


if __name__ == "__main__":
    unittest.main()
