"""Record the same OffScreen scenario after the host has verified process shutdown."""

import hashlib
import json
from pathlib import Path
import platform
import struct
import subprocess
import sys
import zlib


REPO = Path(__file__).resolve().parents[2]
PROJECT = REPO / "tests/Integration/SharedOffScreen"
PAGE = PROJECT.parent / "BrowserLifecycle/fixture/index.html"
VERSIONS = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
DIFFERENCES = json.loads((PROJECT / "platform-differences.json").read_text())
TARGETS = {("win-x64", "official"), ("win-x64", "replacement"),
           ("linux-x64", "portable"), ("osx-arm64", "portable")}


def check_png(path, width, height, points):
    image = path.read_bytes()
    if image[:8] != b"\x89PNG\r\n\x1a\n" or image[12:16] != b"IHDR":
        raise ValueError("DevTools did not return a PNG")
    actual_width, actual_height, depth, color_type, compression, filter_method, interlace = struct.unpack_from(">IIBBBBB", image, 16)
    if ((actual_width, actual_height, depth, compression, filter_method, interlace) != (width, height, 8, 0, 0, 0)
            or color_type not in (2, 6)):
        raise ValueError("Unexpected DevTools PNG layout")
    chunks = []
    position = 8
    while position < len(image):
        length, kind = struct.unpack_from(">I4s", image, position)
        if kind == b"IDAT":
            chunks.append(image[position + 8:position + 8 + length])
        position += length + 12
    pixels = zlib.decompress(b"".join(chunks))
    channels = 3 if color_type == 2 else 4
    stride = width * channels
    if len(pixels) != height * (stride + 1):
        raise ValueError("Unexpected PNG data length")
    previous = bytearray(stride)
    points_by_row = {}
    for x, y, rgb in points:
        points_by_row.setdefault(y, []).append((x, rgb))
    for y in range(height):
        offset = y * (stride + 1)
        filter_type, row = pixels[offset], bytearray(pixels[offset + 1:offset + 1 + stride])
        if filter_type > 4:
            raise ValueError("Invalid PNG filter")
        for x in range(stride):
            left = row[x - channels] if x >= channels else 0
            up = previous[x]
            upper_left = previous[x - channels] if x >= channels else 0
            if filter_type == 4:
                center = left + up - upper_left
                distances = (abs(center - left), abs(center - up), abs(center - upper_left))
                predictor = (left, up, upper_left)[distances.index(min(distances))]
            else:
                predictor = (0, left, up, (left + up) // 2)[filter_type]
            row[x] = (row[x] + predictor) & 255
        for x, rgb in points_by_row.get(y, ()):
            if bytes(row[x * channels:x * channels + 3]) != rgb:
                raise ValueError(f"DevTools screenshot color differs at {x},{y}")
        previous = row
    return len(image)


def text_hash(path):
    # Git worktrees can use either LF or CRLF for the same source.
    return hashlib.sha256(path.read_text(encoding="utf-8").encode()).hexdigest()


def source_hashes():
    return {path.name: text_hash(path) for path in sorted(PROJECT.glob("*.cs"))}


def record_shared(directory, rid, backend):
    observations = json.loads((directory / "observations.json").read_text(encoding="utf-8-sig"))
    if set(observations) != {"json", "count", "promise", "exception", "afterNavigation"}:
        raise ValueError("Incomplete OffScreen observations")
    full, clip = directory / "screenshot.png", directory / "clip.png"
    left, right = bytes.fromhex("db3412"), bytes.fromhex("2468bc")
    check_png(full, 320, 240, [(x, y, left if x < 160 else right)
                              for x in (8, 80, 159, 160, 240, 311) for y in (8, 120, 231)])
    check_png(clip, 64, 40, [(x, y, left) for x in (1, 32, 62) for y in (1, 20, 38)])
    cef = VERSIONS["cef"]
    report = dict(commit=subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip(),
                  upstreamCommit=VERSIONS["upstreamCommit"], cefVersion=cef["version"], apiVersion=cef["apiVersion"],
                  apiHash=cef["distributions"][rid]["apiHash"], rid=rid, backend=backend, os=platform.platform(),
                  tfm="net8.0-windows" if rid == "win-x64" else "net8.0", pageSha256=text_hash(PAGE),
                  sources=source_hashes(),
                  observations=observations, pngSha256=[hashlib.sha256(path.read_bytes()).hexdigest() for path in (full, clip)],
                  pixels={"full": [320, 240, left.hex(), right.hex()], "clip": [64, 40, left.hex()]},
                  exitCode=0, forcedCleanup=False, remainingHelpers=0)
    (directory / "shared-offscreen.json").write_text(json.dumps(report, indent=2) + "\n")
    return report


def compare(reports, targets=TARGETS):
    by_target = {(row["rid"], row["backend"]): row for row in reports}
    if len(reports) != len(targets) or set(by_target) != targets:
        raise ValueError(f"Missing, duplicate or unexpected OffScreen evidence: {list(by_target)}")
    baseline = by_target["win-x64", "official"]
    if (baseline["sources"] != source_hashes() or baseline["pageSha256"] != text_hash(PAGE)
            or baseline["upstreamCommit"] != VERSIONS["upstreamCommit"]
            or baseline["cefVersion"] != VERSIONS["cef"]["version"] or baseline["apiVersion"] != VERSIONS["cef"]["apiVersion"]):
        raise ValueError("Shared OffScreen inputs differ from this checkout")
    for (rid, backend), row in by_target.items():
        if (row["apiHash"] != VERSIONS["cef"]["distributions"][rid]["apiHash"]
                or row["tfm"] != ("net8.0-windows" if rid == "win-x64" else "net8.0")
                or row["exitCode"] != 0 or row["forcedCleanup"] or row["remainingHelpers"] != 0):
            raise ValueError(f"Invalid ABI, TFM or exit for {rid} {backend}")
        changed = [key for key in (row.keys() | baseline.keys()) - DIFFERENCES.keys()
                   if key not in row or key not in baseline or row[key] != baseline[key]]
        if changed or row.keys() != baseline.keys():
            raise ValueError(f"{rid} {backend} differs from official Windows: {changed}")
    return dict(status="passed", commit=baseline["commit"], allowedDifferences=DIFFERENCES, runs=reports)


if __name__ == "__main__":
    if sys.argv[1] == "windows":
        rows = [record_shared(Path(directory), "win-x64", backend)
                for directory, backend in zip(sys.argv[2:], ("official", "replacement"), strict=True)]
        compare(rows, {target for target in TARGETS if target[0] == "win-x64"})
    elif sys.argv[1] == "compare":
        root = Path(sys.argv[2])
        result = compare([json.loads(path.read_text()) for path in sorted(root.rglob("shared-offscreen.json"))])
        (root / "shared-comparison.json").write_text(json.dumps(result, indent=2) + "\n")
    else:
        sys.exit("Use windows <official> <replacement> or compare <reports directory>")
