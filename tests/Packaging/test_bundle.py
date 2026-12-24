"""Check portable bundle layout and republishing on Unix. Native signing runs on macOS CI."""

from pathlib import Path
import plistlib
import struct
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "packaging/Native/osx-arm64"))
import bundle


class BundleLayout(unittest.TestCase):
    def test_custom_renderer_uses_its_own_common_assembly(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            publish = root / "publish"
            publish.mkdir()
            for name in ("Demo", "CefSharp.Core.dll", "Backend.Cef.xml", "SharedOffScreen.pdb"):
                (publish / name).write_text(name)
            framework = root / "Release" / bundle.FRAMEWORK
            framework.mkdir(parents=True)
            (framework / "Chromium Embedded Framework").touch()
            bridge = root / "libBackend.AppKit.dylib"
            bridge.touch()
            with patch.object(bundle.subprocess, "run"):
                bundle.assemble_bundle(root, root, publish, publish, "Demo", False, bridge)
            folder = root / "Demo.app/Contents/Frameworks"
            for suffix in bundle.HELPER_ROLES:
                name = "Demo Helper" + suffix
                binary = folder / (name + ".app") / "Contents/MacOS"
                self.assertEqual((binary / name).read_text(), "Demo")
                for asset in ("CefSharp.Core.dll", "Backend.Cef.xml", "SharedOffScreen.pdb"):
                    self.assertEqual((binary / asset).resolve(strict=True), binary.parent / "Resources" / asset)
                    self.assertEqual((binary / asset).read_text(), asset)

    def test_version_links_and_distinct_apphosts_on_republish(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            publish = root / "publish"
            publish.mkdir()
            framework = root / "Release" / bundle.FRAMEWORK
            framework.mkdir(parents=True)
            (framework / "Chromium Embedded Framework").touch()
            (root / "libBackend.AppKit.dylib").touch()
            (root / "helper").mkdir()
            sidecars = ("Demo.runtimeconfig.json", "Demo.deps.json", "Demo.dll", "Demo.pdb")
            for name in sidecars:
                (publish / name).write_text(name)
            (publish / "libcoreclr.dylib").touch()
            # Minimal arm64 header with one LC_UUID command.
            header = struct.pack("<8I", 0xFEEDFACF, 0x0100000C, 0, 2, 1, 24, 0, 0)
            for exe in (publish / "Demo", root / "helper/Backend.Subprocess"):
                exe.write_bytes(header + struct.pack("<2I16s", 0x1B, 24, bytes(16)))
                exe.chmod(0o755)
            with tarfile.open(root / "bundle.tar", "w") as archive:
                for name in ("Release", "helper", "libBackend.AppKit.dylib"):
                    archive.add(root / name, name)
            with patch.object(bundle, "__file__", str(root / "bundle.py")), patch.object(bundle.subprocess, "run"):
                bundle.deploy(publish, "Demo")
                bundle.deploy(publish, "Demo")
            app = publish / "Demo.app"
            for name in sidecars:
                link = app / "Contents/MacOS" / name
                self.assertEqual(link.readlink(), Path("../Resources") / name)
                self.assertEqual(link.read_text(), name)
            for name in ("libBackend.AppKit.dylib", "libcoreclr.dylib"):
                link = app / "Contents/Resources" / name
                self.assertEqual(link.readlink(), Path("../MacOS") / name)
                self.assertEqual(link.resolve(strict=True), app / "Contents/MacOS" / name)
            current = app / "Contents/Frameworks" / bundle.FRAMEWORK / "Versions/Current"
            self.assertEqual(current.readlink(), Path("A"))
            ids, hosts = set(), set()
            for plist in app.rglob("Info.plist"):
                info = plistlib.loads(plist.read_bytes())
                ids.add(info["CFBundleIdentifier"])
                exe = plist.parent / "MacOS" / info["CFBundleExecutable"]
                self.assertTrue(exe.stat().st_mode & 0o111)
                hosts.add(exe.read_bytes()[-16:])
            self.assertEqual(len(ids), 6)
            self.assertEqual(len(hosts), 6)
            self.assertFalse((app / "Contents/MacOS/Demo.app").exists())


if __name__ == "__main__":
    unittest.main()
