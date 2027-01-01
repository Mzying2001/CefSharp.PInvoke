"""Read redistribution files directly from the verified CEF distribution."""

import json
from pathlib import Path
import sys
import tarfile

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "tools/AbiProbe"))
from verify import get_archive


def windows_credits(payload, rid):
    versions = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
    runtimes = [package for package in versions["packages"]
                if package["id"] in ("chromiumembeddedframework.runtime", f"chromiumembeddedframework.runtime.{rid}")]
    expected = {asset.removeprefix(f"runtimes/{rid}/native/").removeprefix(f"CEF/{rid}/")
                for runtime in runtimes for asset in runtime["ridAssets"][rid]}
    expected.update({"Backend.Cef.dll", "Backend.Cef.Interop.dll", "Backend.Ipc.dll", "Backend.Platform.dll",
                     "Backend.Renderer.dll", "Backend.Subprocess.exe", "Backend.Subprocess.dll",
                     "Backend.Subprocess.deps.json", "Backend.Subprocess.runtimeconfig.json",
                     "CEF-LICENSE.txt", "CefSharp-LICENSE.txt"})
    actual = {file.relative_to(payload).as_posix() for file in payload.rglob("*")
              if file.is_file() and file.suffix.lower() != ".pdb"}
    if expected != actual:
        raise ValueError(f"Unexpected Windows payload difference: {actual ^ expected}")
    archive = get_archive(rid, versions["cef"], REPO / "artifacts/cef-cache")
    name = archive.name.removesuffix(".tar.bz2") + "/CREDITS.html"
    with tarfile.open(archive, "r|bz2") as contents:
        for entry in contents:
            if entry.name == name and entry.isfile():
                (payload / "CEF-CREDITS.html").write_bytes(contents.extractfile(entry).read())
                return
    raise ValueError(f"Missing {name} in {archive}")


if __name__ == "__main__":
    windows_credits(Path(sys.argv[1]), sys.argv[2])
