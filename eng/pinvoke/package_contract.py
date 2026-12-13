"""Validate the managed assets in the finished NuGet feed without loading them."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
PREFIX = "CefSharp.PInvoke."
VERSIONS = json.loads((ROOT / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
PROFILE = ROOT / "contracts" / VERSIONS["contractProfile"]
HASHES = {path: digest for pkg in VERSIONS["packages"] for path, digest in pkg.get("winX64Assets", {}).items()}


def check_surface(expected, actual, name):
    missing = set(expected) - set(actual)
    if missing:
        raise ValueError(f"{name} no longer supplies {sorted(missing)}")


def inspect_package(archive, component, version, rid, directory):
    windows = rid == "win-x64"
    with ZipFile(archive) as contents:
        metadata = ET.fromstring(contents.read(f"{PREFIX}{component}.nuspec")).find("{*}metadata")
        if metadata.findtext("{*}id") != PREFIX + component or metadata.findtext("{*}version") != version:
            raise ValueError(f"Package identity mismatch in {archive}")
        expected = []
        if windows and component != "Runtime":
            expected.append((PREFIX + ("Runtime" if component == "Common" else "Common"), f"[{version}]"))
            if component == "Common":
                expected.append(("System.Runtime.InteropServices.RuntimeInformation", "[4.3.0]"))
        actual = [(d.get("id"), d.get("version")) for d in metadata.findall(".//{*}dependency")]
        if sorted(actual) != sorted(expected):
            raise ValueError(f"{archive} requires {expected}, found {actual}")

        tfm = "net462" if windows else "net8.0"
        runtime = f"runtimes/{rid}/lib/{tfm}/"
        common = ["CefSharp", "CefSharp.Core"]
        backend = ["Backend.Cef", "Backend.Cef.Interop", "Backend.Platform", "Backend.Ipc"]
        if not windows:
            reference = common + ["CefSharp.OffScreen.Portable"]
            implementation = reference + backend + ["Backend.Renderer"]
        elif component == "Runtime":
            reference, implementation = [], backend + ["CefSharp.Core.Runtime"]
        else:
            reference, implementation = common if component == "Common" else ["CefSharp." + component], []
        required = [f"lib/{tfm}/{n}.dll" for n in reference] + [f"{runtime}{n}.dll" for n in implementation]
        assets = [p for p in contents.namelist() if p.startswith(("lib/", "runtimes/", "ref/")) and p.lower().endswith(".dll")]
        if sorted(assets) != sorted(required):
            raise ValueError(f"{archive} expected {required}, found {assets}")

        if not windows:
            documentation = [f"lib/{tfm}/CefSharp.OffScreen.Portable.xml",
                             f"{runtime}CefSharp.OffScreen.Portable.xml", f"{runtime}Backend.Cef.xml"]
        elif component == "Runtime":
            documentation = [f"{runtime}CefSharp.Core.Runtime.xml", f"{runtime}Backend.Cef.xml"]
        else:
            documentation = []
        xml_assets = [p for p in contents.namelist()
                      if p.startswith(("lib/", "runtimes/", "ref/")) and p.lower().endswith(".xml")]
        if sorted(xml_assets) != sorted(documentation):
            raise ValueError(f"{archive} expected documentation {documentation}, found {xml_assets}")
        for path in xml_assets:
            data = contents.read(path)
            doc = ET.fromstring(data)
            assembly = Path(path).stem
            if doc.tag != "doc" or doc.findtext("assembly/name") != assembly or not doc.findall("members/member"):
                raise ValueError(f"{archive} has invalid assembly documentation at {path}")
        if not windows and contents.read(documentation[0]) != contents.read(documentation[1]):
            raise ValueError(f"{archive} has different compile and runtime documentation for CefSharp.OffScreen.Portable")

        for path in assets:
            data = contents.read(path)
            dest = directory / Path(path).name
            digest = None
            if dest.stem in reference:
                prefix = "runtimes/win-x64/lib/net6.0/" if dest.stem in ("CefSharp", "CefSharp.Core") else "lib/net6.0-windows7.0/"
                digest = HASHES[prefix + dest.name]
            if digest and hashlib.sha256(data).hexdigest() != digest:
                raise ValueError(f"Official SHA256 mismatch for {path}")
            if dest.exists() and dest.read_bytes() != data:
                raise ValueError(f"Compile/runtime mismatch for {path}")
            dest.write_bytes(data)


def verify(feed, rid, version):
    windows = rid == "win-x64"
    components = ["Common", "Runtime", "Wpf", "WinForms", "OffScreen"] if windows else ["OffScreen.Portable." + rid]
    with tempfile.TemporaryDirectory() as temp:
        directory = Path(temp)
        for component in components:
            inspect_package(feed / f"{PREFIX}{component}.{version}.nupkg", component, version, rid, directory)
        subprocess.run(["dotnet", "run", "--project", ROOT / "tools/ContractExtractor", "-c", "Release",
                        "--", "--surface", directory], check=True)
        name = "CefSharp.Core.Runtime" if windows else "CefSharp.OffScreen.Portable"
        actual = (directory / (name + ".txt")).read_text().splitlines()
        expected = (PROFILE / (name + ".txt")).read_text().splitlines()
        check_surface(expected, actual, name)
        check_surface([f"protocol {VERSIONS['helperProtocolVersion']}"],
                      (directory / "Backend.Ipc.txt").read_text().splitlines(), "Backend.Ipc")
        report = dict(rid=rid, packageVersion=version, profile=VERSIONS["contractProfile"], required=len(expected),
                      helperProtocolVersion=VERSIONS["helperProtocolVersion"], status="passed",
                      assemblies={p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in directory.glob("*.dll")})
        (feed.parent / "package-contract.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    verify(Path(sys.argv[1]), sys.argv[2], sys.argv[3])
