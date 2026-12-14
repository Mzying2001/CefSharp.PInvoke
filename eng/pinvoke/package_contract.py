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
        if windows and component not in ("Runtime", "Native.win-x64"):
            expected.append((PREFIX + ("Runtime" if component == "Common" else "Common"), f"[{version}]"))
            if component != "Common":
                expected.append((PREFIX + "Native.win-x64", f"[{version}]"))
        actual = [(d.get("id"), d.get("version")) for d in metadata.findall(".//{*}dependency")]
        if sorted(actual) != sorted(expected):
            raise ValueError(f"{archive} requires {expected}, found {actual}")

        tfm = "net8.0"
        if windows and component not in ("Runtime", "Common", "Native.win-x64"):
            tfm += "-windows7.0"
        runtime = f"runtimes/{rid}/lib/{tfm}/"
        common = ["CefSharp", "CefSharp.Core"]
        backend = ["Backend.Cef", "Backend.Cef.Interop", "Backend.Platform", "Backend.Ipc"]
        if not windows:
            reference = common + ["CefSharp.OffScreen.Portable"]
            implementation = reference + backend + ["Backend.Renderer"]
        elif component == "Runtime":
            reference, implementation = ["CefSharp.Core.Runtime"], backend + ["Backend.Renderer", "CefSharp.Core.Runtime"]
        elif component == "Native.win-x64":
            reference, implementation = [], []
        else:
            reference = common if component == "Common" else ["CefSharp." + component]
            implementation = reference
            if component != "Common":
                runtime = f"lib/{tfm}/"
        compile_root = "ref" if windows else "lib"
        required = [f"{compile_root}/{tfm}/{n}.dll" for n in reference] + [f"{runtime}{n}.dll" for n in implementation]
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
            if windows and path.startswith("ref/"):
                dest = directory / "ref" / dest.name
                dest.parent.mkdir(exist_ok=True)
            if component == "Runtime":
                if hashlib.sha256(data).hexdigest() in HASHES.values():
                    raise ValueError(f"Official Runtime in {path}")
            elif dest.stem in reference:
                prefix = "runtimes/win-x64/lib/net6.0/" if dest.stem in ("CefSharp", "CefSharp.Core") else "lib/net6.0-windows7.0/"
                if path.startswith("ref/"):
                    prefix = "ref/net6.0/" if component == "Common" else "ref/net6.0-windows7.0/"
                digest = HASHES[prefix + dest.name]
            if digest and hashlib.sha256(data).hexdigest() != digest:
                raise ValueError(f"Official SHA256 mismatch for {path}")
            if dest.exists() and dest.read_bytes() != data:
                raise ValueError(f"Compile/runtime mismatch for {path}")
            dest.write_bytes(data)
        if windows:
            root = archive.parent.parent
            files = set(assets + xml_assets)
            sources = {}
            if component == "Runtime":
                sources["lib/net8.0/_._"] = ROOT / "packaging/Windows/_._"
                for path in files:
                    origin = "reference" if path.startswith("ref/") else "runtime"
                    sources[path] = root / origin / Path(path).name
            else:
                sources["LICENSE"] = ROOT / "artifacts/runtime/netcore/implementations/LICENSE"
            if component == "Common":
                sources["lib/net8.0/_._"] = ROOT / "packaging/Windows/_._"
                sources[f"buildTransitive/net8.0/{PREFIX}Common.targets"] = ROOT / "packaging/Windows/Common.targets"
                sources.update({"tools/guard/" + p.name: p for p in (root / "guard").glob("*")})
            if component == "Native.win-x64":
                sources[f"buildTransitive/net8.0/{PREFIX}{component}.targets"] = ROOT / "packaging/Windows/CefSharp.PInvoke.Runtime.targets"
                for group in ("bootstrap", "subprocess"):
                    for p in (root / group).rglob("*"):
                        if p.is_file() and p.suffix not in (".pdb", ".obj", ".h", ".lib", ".exp"):
                            sources["tools/win-x64/" + p.relative_to(root).as_posix()] = p
            payload = [p for p in contents.namelist() if not p.startswith(("_rels/", "package/services/metadata/"))
                       and p not in ("[Content_Types].xml", PREFIX + component + ".nuspec")]
            if len(payload) != len(set(payload)) or set(payload) != files | sources.keys():
                raise ValueError(f"Unexpected payload in {archive}: {set(payload) ^ (files | sources.keys())}")
            for path, source in sources.items():
                with contents.open(path) as packed, source.open("rb") as original:
                    if hashlib.file_digest(packed, "sha256").digest() != hashlib.file_digest(original, "sha256").digest():
                        raise ValueError(f"SHA256 mismatch: {path}")


def verify(feed, rid, version):
    windows = rid == "win-x64"
    components = ["Common", "Runtime", "Wpf", "WinForms", "OffScreen", "Native.win-x64"] if windows else ["OffScreen.Portable." + rid]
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
        if windows:
            subprocess.run(["dotnet", "run", "--project", ROOT / "tools/ContractExtractor", "-c", "Release",
                            "--no-build", "--", "--surface", directory / "ref"], check=True)
            reference = (directory / "ref" / (name + ".txt")).read_text().splitlines()
            check_surface(actual, reference, name + " ref")
            check_surface(reference, actual, name + " implementation")
        check_surface([f"protocol {VERSIONS['helperProtocolVersion']}"],
                      (directory / "Backend.Ipc.txt").read_text().splitlines(), "Backend.Ipc")
        report = dict(rid=rid, packageVersion=version, profile=VERSIONS["contractProfile"], required=len(expected),
                      helperProtocolVersion=VERSIONS["helperProtocolVersion"], status="passed",
                      assemblies={p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in directory.glob("*.dll")})
        if windows:
            report["packages"] = {}
            for component in components:
                path = feed / f"{PREFIX}{component}.{version}.nupkg"
                with path.open("rb") as stream:
                    report["packages"][path.name] = hashlib.file_digest(stream, "sha256").hexdigest()
        (feed.parent / "package-contract.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    verify(Path(sys.argv[1]), sys.argv[2], sys.argv[3])
