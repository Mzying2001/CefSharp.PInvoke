"""Negative checks for the Switch evidence gates. No browsers or live files are changed."""

import copy
import json
import official
import shutil
import tempfile
import unittest
from pathlib import Path

import verify_report as checks


class SwitchChecks(unittest.TestCase):
    def test_rejects_unrelated_project_edit(self):
        name = "WinFormsFixture/WinFormsFixture.csproj"
        original = (checks.FIXTURES / name).read_bytes()
        official = checks.VERSIONS["officialVersion"]
        version = official + "-preview.1"
        switched = original.replace(b"CefSharp.WinForms.NETCore", b"CefSharp.PInvoke.WinForms").replace(
            f"[{official}]".encode(), f"[{version}]".encode())
        switched = switched.replace(b' />', f' /><PackageReference Include="CefSharp.PInvoke.Native.win-x64" Version="[{version}]" />'.encode(), 1)
        self.assertIn("PackageReference", checks.reference_diff(name, original, switched, "WinForms", version))
        with self.assertRaisesRegex(ValueError, "outside approved"):
            checks.reference_diff(name, original, switched.replace(b"net8.0-windows", b"net9.0-windows"), "WinForms", version)

    def test_rejects_central_version_and_explicit_common_drift(self):
        official = checks.VERSIONS["officialVersion"]
        version = official + "-windows.abc"
        for name, control in (("OffScreenFixture/Directory.Packages.props", "OffScreen"),
                              ("OfficialFixture/OfficialFixture.csproj", "Wpf")):
            original = (checks.FIXTURES / name).read_bytes()
            switched = original.replace(b'CefSharp.Common.NETCore', b'CefSharp.PInvoke.Common').replace(
                f'CefSharp.{control}.NETCore'.encode(), f'CefSharp.PInvoke.{control}'.encode()).replace(
                f"[{official}]".encode(), f"[{version}]".encode())
            tag = "PackageVersion" if name.endswith(".props") else "PackageReference"
            native = f'<{tag} Include="CefSharp.PInvoke.Native.win-x64" Version="[{version}]" />'.encode()
            switched = switched.replace(b" />", b" />" + native, 1)
            checks.reference_diff(name, original, switched, control, version)
            with self.assertRaisesRegex(ValueError, "missing or duplicate"):
                checks.reference_diff(name, original, switched.replace(version.encode(), b"1.0.0", 1), control, version)

    def test_rejects_source_and_plugin_changes(self):
        with tempfile.TemporaryDirectory() as temp:
            stage = Path(temp) / "official"
            source = stage / "source"
            for name in checks.INPUTS:
                if name.startswith("WinFormsFixture/") or name in {
                        "BrowserChecks.cs", "OfficialFixture/Fixture.html", "OfficialFixture/plugins/FrozenPlugin.dll"}:
                    (source / name).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(checks.FIXTURES / name, source / name)
            checks.check_sources(stage, "WinForms", "")
            for name in ("WinFormsFixture/Program.cs", "OfficialFixture/plugins/FrozenPlugin.dll"):
                with self.subTest(file=name):
                    (source / name).write_bytes(b"changed")
                    with self.assertRaisesRegex(ValueError, "SHA256"):
                        checks.check_sources(stage, "WinForms", "")
                    shutil.copyfile(checks.FIXTURES / name, source / name)

    def test_rejects_changed_runtime_and_rollback_residue(self):
        original = {"sourceSha256": {}, "restoreGraph": {}, "publishedFiles": {
            checks.RUNTIME: {"source": "official", "sha256": "expected"}}}
        restored = copy.deepcopy(original)
        phases = {"official": original, "restored": restored}
        checks.check_round_trip({}, {}, {}, phases)
        for name in (checks.RUNTIME, "subprocess/Backend.Subprocess.exe"):
            with self.subTest(asset=name):
                restored["publishedFiles"] = copy.deepcopy(original["publishedFiles"])
                restored["publishedFiles"][name] = {"source": "local", "sha256": "wrong"}
                with self.assertRaisesRegex(ValueError, "publishedFiles"):
                    checks.check_round_trip({}, {}, {}, phases)

    def test_official_observations(self):
        evidence = checks.FIXTURES / "evidence/win-x64"
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            for control in checks.PROJECTS:
                smoke = root / "smoke"
                shutil.copyfile(evidence / f"{control}-deployment.json", root / "deployment.json")
                shutil.copytree(evidence / "smoke-1" / control, smoke)
                first = official.smoke(root, control)
                shutil.copytree(evidence / "smoke-2" / control, smoke, dirs_exist_ok=True)
                self.assertEqual(first, official.smoke(root, control))
                browser = checks.read(smoke / "browser.json")
                for change in ({"modules": browser["modules"] + ["other/libcef.dll"]},
                               {"javascript": {}}, {"runtime": "8.0.31"}, {"helperPath": "different.exe"}):
                    (smoke / "browser.json").write_text(json.dumps(browser | change))
                    with self.assertRaises(ValueError):
                        official.smoke(root, control)
                shutil.rmtree(smoke)

    def test_rejects_behavior_changes(self):
        baseline = {"events": ["initialized", "disposed"], "javascript": {"exception": "fixture-js-error"}}
        for changed in ({"events": list(reversed(baseline["events"]))}, {"javascript": {"exception": ""}}):
            with self.subTest(change=changed), self.assertRaisesRegex(ValueError, "Behavior changed"):
                checks.check_round_trip(baseline, baseline | changed, baseline, {})


if __name__ == "__main__":
    unittest.main()
