"""Reject incomplete or mixed native build outputs before invoking NuGet."""

import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "eng/pinvoke"))
import candidate


class CandidateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.version = candidate.VERSIONS["officialVersion"] + "-candidate.test"
        self.identity = candidate.identity(self.version, "Release")
        for rid in candidate.RIDS:
            self.create(rid, rid)

    def create(self, folder, rid, **changes):
        root = self.root / folder
        root.mkdir(exist_ok=True)
        (root / "asset").write_bytes(b"original")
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

    def test_mixed_inputs(self):
        for field in self.identity:
            self.create("linux-x64", "linux-x64", **{field: "other"})
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "Mixed"):
                self.read()

    def test_changed_asset(self):
        (self.root / "osx-arm64/asset").write_bytes(b"tampered")
        with self.assertRaisesRegex(ValueError, "hash mismatch"):
            self.read()


if __name__ == "__main__":
    unittest.main()
