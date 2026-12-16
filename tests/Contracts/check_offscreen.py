"""Check the portable control against the locked Windows implementation."""

import hashlib
import json
from pathlib import Path
import sys


def surface(directory):
    return set((directory / "CefSharp.OffScreen.txt").read_text(encoding="utf-8").splitlines())


def digest(directory):
    return hashlib.sha256((directory / "CefSharp.OffScreen.dll").read_bytes()).hexdigest()


def check(desktop, control):
    original, actual = surface(desktop), surface(control)
    allowed = {"System.Runtime", "CefSharp", "CefSharp.Core", "System.Drawing.Primitives",
               "System.ComponentModel.TypeConverter", "System.ComponentModel.Primitives",
               "System.Threading", "System.Runtime.InteropServices", "System.Collections"}
    unexpected = {line for line in actual if line.startswith("dependency ") and line[11:] not in allowed}
    if unexpected:
        raise ValueError(f"Unexpected control dependencies: {unexpected}")
    excluded = ("CefSharp.OffScreen.BitmapBuffer::CreateBitmap ",
                "CefSharp.OffScreen.ChromiumWebBrowser::ScreenshotAsync ",
                "CefSharp.OffScreen.ChromiumWebBrowser::ScreenshotOrNull ",
                "CefSharp.OffScreen.PopupBlending::", "type CefSharp.OffScreen.PopupBlending ")
    expected = {line for line in original if not line.startswith(("dependency ", *excluded))}
    signatures = {line for line in actual if not line.startswith("dependency ")}
    if signatures != expected:
        raise ValueError(f"Missing: {sorted(expected - signatures)}; added: {sorted(signatures - expected)}")
    result = {"desktop": digest(desktop), "control": digest(control), "matched": len(signatures),
              "excluded": sorted(line for line in original if line.startswith(excluded))}
    (control / "api.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f"OffScreen: matched {len(signatures)} contract entries.")


if __name__ == "__main__":
    check(Path(sys.argv[1]), Path(sys.argv[2]))
