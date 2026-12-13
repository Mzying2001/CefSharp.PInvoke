"""Negative checks for upgrade manifests and rollback evidence."""
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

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
        abi = dict(rid=rid, apiVersion=1, cefVersion="1", apiHash="api", generation=dict(distributionSha256="old"))
        with self.assertRaisesRegex(ValueError, "native combination"):
            upgrade.verify_abi(manifest, rid, abi)

    def test_reject_wrong_profile_protocol_or_assembly(self):
        manifest = dict(packageVersion="2", helperProtocolVersion=3, contractProfile="2",
                        officialPackages=[dict(assets={"runtimes/win-x64/lib/net6.0/CefSharp.dll": "original"})])
        contract = dict(status="passed", rid="win-x64", packageVersion="2", profile="2",
                        helperProtocolVersion=3, assemblies={"CefSharp.dll": "original"})
        upgrade.verify_package(manifest, "win-x64", contract)
        for change in (dict(profile="1"), dict(helperProtocolVersion=2), dict(assemblies={"CefSharp.dll": "old"})):
            with self.subTest(change=change), self.assertRaises(ValueError):
                upgrade.verify_package(manifest, "win-x64", contract | change)

    def test_reject_mixed_helper(self):
        rid = "win-x64"
        manifest = dict(officialVersion="2", upstreamCommit="abc", packageVersion="2-preview",
                        nativePackage=dict(winX64Assets={"runtimes/win-x64/native/libcef.dll": "native"}))
        row = dict(rid=rid, status="passed", officialVersion="2", upstreamCommit="abc", publishedFiles=[
            dict(path="subprocess/libcef.dll", sha256="native"),
            dict(path="subprocess/Backend.Subprocess.exe", source="CefSharp.PInvoke.Runtime/1-preview/tools/helper")])
        with self.assertRaisesRegex(ValueError, "Mixed asset"):
            upgrade.verify_deployment(manifest, rid, row)

    def test_reject_changed_business_source(self):
        version = dict(consumerCommit="demo", packageVersion="2-preview", officialVersion="2")
        row = dict(passed=True, exitCode=0, checks={"smoke": True}, environment={"cefSharpVersion": "2.0"},
                   sourceSha256={"Demo.cs": "source"}, restoreGraph=["CefSharp.Wpf/2"])
        candidate = row | dict(sourceSha256={"Demo.cs": "modified"}, restoreGraph=["CefSharp.PInvoke.Wpf/2-preview"])
        result = dict(commit="sha", consumerCommit="demo", packageVersion="2-preview",
                      phases=dict(official=row, replacement=candidate, restored=row))
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "business.json"
            path.write_text(json.dumps(result))
            with self.assertRaisesRegex(ValueError, "Consumer difference"):
                upgrade.verify_business([path], [version], ["sha"])

    def test_reject_partial_rollback(self):
        with tempfile.TemporaryDirectory() as temp, patch.object(upgrade, "tree", side_effect=lambda commit: commit):
            folders = []
            for number, commit in enumerate(("a", "b", "contaminated", "b")):
                folder = Path(temp) / str(number)
                folder.mkdir()
                (folder / "release-verification.json").write_text(json.dumps(dict(run=number, commit=commit)))
                folders.append(folder)
            with self.assertRaisesRegex(ValueError, "restoration"):
                upgrade.round_trip(folders)


if __name__ == "__main__":
    unittest.main()
