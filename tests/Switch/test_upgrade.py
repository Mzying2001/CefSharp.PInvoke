"""Negative checks for current candidate evidence."""
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
import verify_upgrade as upgrade
from compare_versions import compare


class UpgradeTests(unittest.TestCase):
    def test_signature_and_behavior_changes(self):
        before = dict(behavior=["original"]), {"Get(Int32)", "Set()"}
        after = dict(behavior=["updated"]), {"Get(String)", "Set()"}
        result = compare(before, after)
        self.assertTrue(result["behaviorChanged"])
        self.assertEqual(result["added"], ["Get(String)"])
        self.assertEqual(result["removed"], ["Get(Int32)"])

    def test_reject_wrong_distribution(self):
        rid = "linux-x64"
        manifest = dict(apiVersion=1, cefVersion="1", distributions={rid: dict(apiHash="api", sha256="expected")})
        abi = dict(rid=rid, processArchitecture="x64", pointerSize=8, apiVersion=1, cefVersion="1", apiHash="api", generation=dict(distributionSha256="old"))
        with self.assertRaisesRegex(ValueError, "native combination"):
            upgrade.verify_abi(manifest, rid, abi)

    def test_reject_wrong_profile_protocol_or_assembly(self):
        manifest = dict(packageVersion="2", helperProtocolVersion=3, contractProfile="2",
                        officialPackages=[dict(assets={"runtimes/win-x64/lib/net6.0/CefSharp.dll": "original"})])
        contract = dict(status="passed", rids=["win-x64"], packageVersion="2", profile="2",
                        helperProtocolVersion=3, assemblies={"CefSharp.dll": "original"})
        upgrade.verify_package(manifest, "win-x64", contract)
        for change in (dict(profile="1"), dict(helperProtocolVersion=2), dict(assemblies={"CefSharp.dll": "old"})):
            with self.subTest(change=change), self.assertRaises(ValueError):
                upgrade.verify_package(manifest, "win-x64", contract | change)

    def test_reject_mixed_helper(self):
        rid = "win-x64"
        manifest = dict(officialVersion="2", upstreamCommit="abc", packageVersion="2-preview",
                        nativePackages={rid: dict(ridAssets={rid: {"runtimes/win-x64/native/libcef.dll": "native"}})})
        row = dict(rid=rid, status="passed", officialVersion="2", upstreamCommit="abc", publishedFiles=[
            dict(path="subprocess/libcef.dll", sha256="native"),
            dict(path="subprocess/Backend.Subprocess.exe", source="CefSharp.PInvoke.Runtime/1-preview/tools/helper")])
        with self.assertRaisesRegex(ValueError, "Mixed asset"):
            upgrade.verify_deployment(manifest, rid, row)

    def test_reject_changed_business_source(self):
        version = dict(consumerCommit="demo", packageVersion="2-preview", officialVersion="2")
        row = dict(passed=True, exitCode=0, checks={"smoke": True}, environment={"cefSharpVersion": "2.0"},
                   sourceSha256={"Demo.cs": "source"}, restoreGraph=["CefSharp.Wpf.NETCore/2"])
        candidate = row | dict(sourceSha256={"Demo.cs": "modified"}, restoreGraph=["CefSharp.PInvoke.Wpf/2-preview"])
        result = dict(commit="sha", consumerCommit="demo", packageVersion="2-preview",
                      phases=dict(official=row, replacement=candidate, restored=row))
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "business.json"
            path.write_text(json.dumps(result))
            with self.assertRaisesRegex(ValueError, "Consumer difference"):
                upgrade.verify_business([path], [version], ["sha"])

    def test_reject_unexpected_unresolved_reference(self):
        member = dict(token="1", signature="Get(Int32)")
        gaps = [dict(caller="Core", rids=["linux-x64"], members=[member])]
        ref = member | dict(target=None)
        caller = dict(assembly="Core", references=[ref])
        report = dict(status="passed", commit="sha", rid="linux-x64", productionUnresolvedReferences=1,
                      production=dict(references=[caller]))
        upgrade.verify_binding(report, "linux-x64", "sha", gaps)
        ref["signature"] = "Get(String)"
        with self.assertRaisesRegex(ValueError, "unresolved"):
            upgrade.verify_binding(report, "linux-x64", "sha", gaps)
        caller["references"].append(member | dict(target=None))
        report["productionUnresolvedReferences"] = 2
        with self.assertRaisesRegex(ValueError, "unresolved"):
            upgrade.verify_binding(report, "linux-x64", "sha", gaps)

    def test_control_signature_and_dependency(self):
        sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "Contracts"))
        from check_offscreen import check
        with tempfile.TemporaryDirectory() as temp:
            desktop, control = Path(temp) / "desktop", Path(temp) / "control"
            for directory in (desktop, control):
                directory.mkdir()
                (directory / "CefSharp.OffScreen.dll").write_bytes(b"control")
                (directory / "CefSharp.OffScreen.txt").write_text("Get(Int32)")
            check(desktop, control)
            for surface in ("Get(String)", "Get(Int32)\ndependency PresentationCore"):
                (control / "CefSharp.OffScreen.txt").write_text(surface)
                with self.assertRaises(ValueError):
                    check(desktop, control)


if __name__ == "__main__":
    unittest.main()
