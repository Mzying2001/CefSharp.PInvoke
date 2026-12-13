"""Check release evidence for packaged Windows controls and macOS deployments."""

import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
from release_evidence import macos_processes, packaged_controls


class MacDeploymentTests(unittest.TestCase):
    def test_requires_each_manifest_and_clean_sandboxed_process(self):
        modes = ("framework", "framework-single", "self-contained", "self-contained-single")
        manifests = {mode: f"{mode}/publish-manifest.json" for mode in modes}
        process = dict(outcome="Passed", browserExitCode=0, remainingHelpers=0, forcedCleanup=False,
                       sandboxEnabled=True, switches=["--use-mock-keychain"],
                       children=[dict(role="renderer", seatbeltClient=True)])
        rows = [dict(mode=mode, manifest=path, process=process) for mode, path in manifests.items()]
        macos_processes(rows, manifests)
        for change in (dict(outcome="Failed"), dict(browserExitCode=1), dict(remainingHelpers=1),
                       dict(forcedCleanup=True), dict(sandboxEnabled=False), dict(switches=[]),
                       dict(children=[]), dict(children=[dict(role="renderer", seatbeltClient=False)])):
            with self.subTest(change=change), self.assertRaises(ValueError):
                macos_processes(rows[:-1] + [dict(rows[-1], process=process | change)], manifests)
        for invalid in (rows[:-1], rows[:-1] + [rows[0]], rows[:-1] + [dict(rows[-1], manifest="wrong")]):
            with self.assertRaises(ValueError):
                macos_processes(invalid, manifests)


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
