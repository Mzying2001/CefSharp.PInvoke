"""Run after build.ps1 has restored the official inputs."""

import json
from pathlib import Path
import shutil
import sys
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "eng/pinvoke"))
from prepare_offscreen import MANIFEST, prepare


class OffScreenSources(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.inputs = Path(folder.name)
        self.output = self.inputs / "compiled"
        for name in ("source.zip", "CefSharp.snk"):
            shutil.copyfile(ROOT / "artifacts/runtime/netcore" / name, self.inputs / name)

    def test_bad_inputs(self):
        for name in ("source.zip", "CefSharp.snk"):
            with self.subTest(name=name):
                path = self.inputs / name
                original = path.read_bytes()
                path.write_bytes(original + b"!")
                with self.assertRaisesRegex(ValueError, name):
                    prepare(self.inputs, self.output)
                path.write_bytes(original)
                self.assertFalse(self.output.exists())

    def test_bad_edit(self):
        manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
        manifest["CefSharp.OffScreen/BitmapBuffer.cs"]["edits"][0][2] = "unexpected"
        path = self.inputs / "edits.json"
        path.write_text(json.dumps(manifest), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "BitmapBuffer.cs"):
            prepare(self.inputs, self.output, path)
        self.assertFalse(self.output.exists())

    def test_allowlist(self):
        prepare(self.inputs, self.output)
        self.assertTrue((self.output / "LICENSE").is_file())
        self.assertEqual(len(list(self.output.glob("*.cs"))), 7)
        (self.output / "unexpected.cs").touch()
        with self.assertRaisesRegex(ValueError, "unexpected.cs"):
            prepare(self.inputs, self.output)


if __name__ == "__main__":
    unittest.main()
