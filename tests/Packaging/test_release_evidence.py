"""Check release evidence for packaged Windows controls and macOS deployments."""

import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
from product_version import version_base
from release_evidence import LOCK, RIDS, verify_feed, verify_process, macos_processes, packaged_controls, windows_deployment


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


class FeedTests(unittest.TestCase):
    def test_wow64_requires_a_32_bit_process_on_an_x64_host(self):
        abi = dict(rid="win-x86", hostRid="win-x64", processArchitecture="x86", pointerSize=4)
        verify_process(abi, "win-x86")
        for change in (dict(pointerSize=8), dict(processArchitecture="x64"), dict(hostRid="win-arm64")):
            with self.assertRaises(ValueError):
                verify_process(abi | change, "win-x86")

    def test_reject_mixed_or_missing_packages(self):
        version = version_base(LOCK) + "-candidate.123.1"
        names = ["Common", "Runtime", "OffScreen", "WinForms", "Wpf"] + ["Native." + rid for rid in RIDS]
        packages = {f"CefSharp.PInvoke.{name}.{version}.nupkg": "a" * 64 for name in names}
        contract = dict(commit="sha", configuration="Release", packageVersion=version, packages=packages,
                        rids=list(RIDS), runtimeHashes={rid: "f" * 64 for rid in RIDS})
        verify_feed(contract, "sha", "123", packages)
        for change in (dict(rids=list(RIDS) + [RIDS[0]]), dict(runtimeHashes={}), dict(commit="other"), dict(packageVersion=version + "0"),
                       dict(packages=packages | {next(iter(packages)): "b" * 64})):
            with self.assertRaises(ValueError):
                verify_feed(contract | change, "sha", "123", packages)
        packages.popitem()
        with self.assertRaises(ValueError):
            verify_feed(contract, "sha", "123", packages)


class WindowsDeploymentTests(unittest.TestCase):
    def test_requires_sandbox_and_unique_runtime(self):
        files = ["App.exe", "App.exe.cef", "managed/App.dll", "managed/CefSharp.Core.Runtime.dll", "subprocess/libcef.dll"]
        process = dict(exitCode=0, javascript="页面 42", rendererPath="C:/App.exe", restrictedRenderer=True)
        report = dict(directPackage="CefSharp.PInvoke.Wpf", framework="net8.0-windows7.0", configuration="Release",
                      publishedFiles=[{"path": name} for name in files], process=process)
        self.assertEqual(windows_deployment(report), ("CefSharp.PInvoke.Wpf", "Release"))
        for change in (dict(process=process | {"restrictedRenderer": False}), dict(configuration="Debug"),
                       dict(publishedFiles=report["publishedFiles"] + [{"path": "CefSharp.Core.Runtime.dll"}])):
            with self.assertRaises(ValueError):
                windows_deployment(report | change)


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
