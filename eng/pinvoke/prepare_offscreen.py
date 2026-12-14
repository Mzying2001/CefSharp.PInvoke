"""Extract only the reviewed CefSharp sources and verify the edited content."""

import hashlib
import json
from pathlib import Path
import sys
import zipfile


ROOT = Path(__file__).resolve().parents[2]
MANIFEST = ROOT / "src/CefSharp.OffScreen/sources.json"


def verify(name, data, expected):
    if hashlib.sha256(data).hexdigest() != expected:
        raise ValueError(f"SHA256 mismatch for {name}")


def prepare(inputs, destination, manifest=MANIFEST):
    lock = json.loads(Path(__file__).with_name("versions.lock.json").read_text(encoding="utf-8"))
    archive = inputs / "source.zip"
    verify(archive.name, archive.read_bytes(), lock["upstreamSource"]["sha256"])
    verify("CefSharp.snk", (inputs / "CefSharp.snk").read_bytes(), lock["upstreamStrongNameKeySha256"])
    files = json.loads(manifest.read_text(encoding="utf-8"))
    prepared = {}
    with zipfile.ZipFile(archive) as source:
        for path, spec in files.items():
            data = source.read(f"CefSharp-{lock['upstreamCommit']}/{path}")
            lines = data.decode("utf-8-sig").splitlines()
            # Edits use inclusive, one-based line ranges in the pinned archive.
            limit = len(lines) + 1
            for first, last, replacement in reversed(spec["edits"]):
                if not 1 <= first <= last < limit:
                    raise ValueError(f"Invalid edit for {path} at line {first}")
                lines[first - 1:last] = replacement.splitlines()
                limit = first
            result = ("\n".join(lines) + "\n").encode()
            verify(path, result, spec["sha256"])
            prepared[Path(path).name] = result
    destination.mkdir(parents=True, exist_ok=True)
    unexpected = {file.name for file in destination.glob("*.cs")} - prepared.keys()
    if unexpected:
        raise ValueError(f"Unexpected OffScreen sources: {unexpected}")
    for name, data in prepared.items():
        output = destination / name
        if not output.exists() or output.read_bytes() != data:
            output.write_bytes(data)


if __name__ == "__main__":
    prepare(Path(sys.argv[1]), Path(sys.argv[2]))
