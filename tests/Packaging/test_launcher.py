"""Check the packaged resource tool with private outputs and a real consumer assembly."""

from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile

from launcher import require, verify_launcher


def exercise(tools, assembly, icon):
    tool = tools / "launcher/Launcher.dll"
    template = tools / "bootstrap/bootstrap.exe"
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)

        def generate(name, image=icon, source=template, entry=assembly, success=True):
            output = root / (name + ".exe")
            result = subprocess.run(["dotnet", tool, source, entry, output], capture_output=True,
                                    env=dict(os.environ, CefLauncherIcon=str(image)))
            if success:
                require(result.returncode == 0, result.stderr)
                verify_launcher(template, output, entry, image)
            else:
                require(result.returncode != 0 and b"CSPINVOKE004" in result.stderr, result.stderr)
            return output

        with ThreadPoolExecutor(max_workers=2) as pool:
            first, second = pool.map(generate, ("First", "Second"))
        require(first.read_bytes() != second.read_bytes(), "Shared launcher identity")
        stamp = first.stat().st_mtime_ns
        generate("First")
        require(first.stat().st_mtime_ns == stamp, "Unchanged EXE rewritten")
        generate("First", "")
        require(first.stat().st_mtime_ns != stamp, "Stale icon")
        previous = first.read_bytes()
        broken = root / "invalid.ico"
        broken.write_bytes(b"invalid")
        generate("First", broken, success=False)
        generate("First", entry=root / "missing.dll", success=False)
        with first.open("rb"):
            generate("First", success=False)
        require(first.read_bytes() == previous, "Failed edit replaced a valid EXE")

        altered = bytearray(second.read_bytes())
        header = struct.unpack_from("<I", altered, 60)[0]
        section = header + 24 + struct.unpack_from("<H", altered, header + 20)[0]
        require(altered[section:section + 5] == b".text", "Unexpected first section")
        altered[struct.unpack_from("<I", altered, section + 20)[0]] ^= 1
        second.write_bytes(altered)
        try:
            verify_launcher(template, second, assembly, icon)
        except ValueError as error:
            require("Launcher code" in str(error), error)
        else:
            raise ValueError("Changed launcher code accepted")
        shutil.copyfile(str(template) + ".sha256", str(second) + ".sha256")
        generate("First", source=second, success=False)


if __name__ == "__main__":
    exercise(*map(Path, sys.argv[1:]))
