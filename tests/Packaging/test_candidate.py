"""Reject incomplete or mixed native build outputs before invoking NuGet."""

import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
from product_version import product_version, version_base
import candidate


class VersionTests(unittest.TestCase):
    def test_package_and_assembly_versions(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            props = shutil.copy(candidate.LOCK.with_name("Version.props"), root)
            for revision, label, suffix in ((0, "", ""), (0, "preview.1", "-preview.1"),
                                            (2, "rc.1", ".2-rc.1"), (2, "", ".2")):
                with self.subTest(revision=revision, label=label):
                    lock = dict(officialVersion="158.0.70", pinvokeRevision=revision, pinvokePrerelease=label)
                    (root / "versions.lock.json").write_text(json.dumps(lock))
                    self.assertEqual(product_version(lock), "158.0.70" + suffix)
                    result = subprocess.check_output(["dotnet", "msbuild", props, "-nologo",
                                                      "-target:ValidateProductVersion",
                                                      "-getProperty:Version,PackageVersion,AssemblyVersion,FileVersion"])
                    self.assertEqual(json.loads(result)["Properties"], dict(
                        Version=product_version(lock), PackageVersion=product_version(lock),
                        AssemblyVersion="158.0.70.0", FileVersion=f"158.0.70.{revision}"))

    def test_invalid_version(self):
        for change in (dict(officialVersion="1.2.3.4"), dict(pinvokeRevision=-1),
                       dict(pinvokeRevision=65536), dict(pinvokePrerelease="rc.0")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                product_version(candidate.VERSIONS | change)


class CandidateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.version = version_base(candidate.VERSIONS) + "-candidate.test"
        self.identity = candidate.identity(self.version, "Release")
        for rid in candidate.RIDS:
            self.create(rid, rid)

    def create(self, folder, rid, **changes):
        root = self.root / folder
        root.mkdir(exist_ok=True)
        (root / "asset").write_bytes(b"original")
        for name in candidate.CONTRACT:
            (root / name).write_bytes(b"shared")
        document = dict(self.identity, rid=rid, files=candidate.files(root))
        document.update(changes)
        (root / "manifest.json").write_text(json.dumps(document))

    def read(self):
        return candidate.read_inputs(self.root, self.version, "Release")

    def test_missing_and_duplicate(self):
        self.assertEqual(set(self.read()), set(candidate.RIDS))
        self.create("duplicate", "win-x64")
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            self.read()
        (self.root / "duplicate/manifest.json").unlink()
        (self.root / "win-x64/manifest.json").unlink()
        with self.assertRaisesRegex(ValueError, "Missing"):
            self.read()

    def test_product_and_candidate_revisions(self):
        self.version = product_version(candidate.VERSIONS)
        self.identity = candidate.identity(self.version, "Release")
        for rid in candidate.RIDS:
            self.create(rid, rid)
        self.assertEqual(set(self.read()), set(candidate.RIDS))
        self.version = version_base(candidate.VERSIONS) + ".99-candidate.test"
        with self.assertRaisesRegex(ValueError, "locked product version"):
            self.read()

    def test_mixed_inputs(self):
        for field in self.identity:
            self.create("linux-x64", "linux-x64", **{field: "other"})
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "Mixed"):
                self.read()

    def test_local_input_identity(self):
        rid = "win-x86"
        root = self.root / rid
        self.assertEqual(candidate.read_inputs(root, self.version, "Release", rid), {rid: root})
        with self.assertRaisesRegex(ValueError, "Mixed"):
            candidate.read_inputs(root, self.version, "Debug", rid)
        with self.assertRaisesRegex(ValueError, "Missing"):
            candidate.read_inputs(root, self.version, "Release")

    def test_missing_shared_assembly(self):
        root = self.root / "linux-arm64"
        (root / next(iter(candidate.CONTRACT))).unlink()
        (root / "manifest.json").write_text(json.dumps(dict(self.identity, rid=root.name, files=candidate.files(root))))
        with self.assertRaisesRegex(ValueError, "Missing shared"):
            self.read()

    def test_changed_asset(self):
        (self.root / "osx-arm64/asset").write_bytes(b"tampered")
        with self.assertRaisesRegex(ValueError, "hash mismatch"):
            self.read()

    def test_exact_dependencies(self):
        metadata = ET.fromstring(f"""<metadata><dependencies><group targetFramework="net8.0">
            <dependency id="CefSharp.PInvoke.Runtime" version="[{self.version}]"/>
            </group></dependencies></metadata>""")
        candidate.check_dependencies(metadata, "Common", self.version)
        group = metadata.find("dependencies/group")
        group.set("targetFramework", "net8.0-windows7.0")
        with self.assertRaisesRegex(ValueError, "dependencies"):
            candidate.check_dependencies(metadata, "Common", self.version)
        group.set("targetFramework", "net8.0")
        group.find("dependency").set("version", self.version)
        with self.assertRaisesRegex(ValueError, "dependencies"):
            candidate.check_dependencies(metadata, "Common", self.version)

    def test_feed_members_and_hashes(self):
        feed = self.root / "feed"
        feed.mkdir()
        for name in ("Common", "Runtime", "OffScreen", "Wpf", "WinForms",
                     *("Native." + rid for rid in candidate.RIDS)):
            path = feed / f"{candidate.PREFIX}{name}.{self.version}.nupkg"
            path.write_text(name)
        manifest = self.root / "package-contract.json"
        manifest.write_text(json.dumps(dict(
            status="passed", profile=candidate.VERSIONS["contractProfile"],
            helperProtocolVersion=candidate.VERSIONS["helperProtocolVersion"],
            packageVersion=self.version, packages=candidate.files(feed), rids=candidate.RIDS)))
        self.assertEqual(self.version, candidate.validate_feed(feed, manifest))
        path.write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "SHA256"):
            candidate.validate_feed(feed, manifest)
        path.unlink()
        with self.assertRaisesRegex(ValueError, "package set"):
            candidate.validate_feed(feed, manifest)


if __name__ == "__main__":
    unittest.main()
