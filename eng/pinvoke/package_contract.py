"""Validate the managed assets in the finished NuGet feed without loading them."""
import hashlib
import json
import tarfile
from pathlib import Path
import xml.etree.ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
PREFIX = "CefSharp.PInvoke."
PACKAGE_ICON = ROOT / "assets/icons/icon-128.png"
VERSIONS = json.loads((ROOT / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
RUNTIME = "CefSharp.Core.Runtime.dll"


def check_surface(expected, actual, name):
    missing = set(expected) - set(actual)
    if missing:
        raise ValueError(f"{name} no longer supplies {sorted(missing)}")


def check_icon(contents, metadata):
    if (metadata.findtext("{*}icon") != PACKAGE_ICON.name or PACKAGE_ICON.name not in contents.namelist()
            or contents.read(PACKAGE_ICON.name) != PACKAGE_ICON.read_bytes()):
        raise ValueError(f"Invalid package icon in {contents.filename}")


def check_dependencies(metadata, component, version):
    desktop = "net8.0-windows7.0"
    expected = {}
    if component in ("OffScreen", "WinForms", "Wpf"):
        expected[desktop] = ["Common"]
    if component in ("Runtime", "Common", "OffScreen"):
        expected["net8.0"] = {"Runtime": [], "Common": ["Runtime"], "OffScreen": ["Common"]}[component]
    groups = metadata.findall("{*}dependencies/{*}group")
    actual = {group.get("targetFramework"): sorted((item.get("id"), item.get("version")) for item in group)
              for group in groups}
    if (len(groups) != len(expected) or metadata.findall("{*}dependencies/{*}dependency") or
            actual != {tfm: [(PREFIX + name, f"[{version}]") for name in names] for tfm, names in expected.items()}):
        raise ValueError(f"Unexpected dependencies for {component}: {actual}")
    frameworks = [(group.get("targetFramework"), item.get("name"))
                  for group in metadata.findall("{*}frameworkReferences/{*}group") for item in group]
    required = "Microsoft.WindowsDesktop.App." + ("WPF" if component == "Wpf" else "WindowsForms")
    if frameworks != ([(desktop, required)] if desktop in expected else []):
        raise ValueError(f"Unexpected framework references for {component}: {frameworks}")


def check_archive(path, component, version):
    with ZipFile(path) as archive:
        metadata = ET.fromstring(archive.read(f"{PREFIX}{component}.nuspec")).find("{*}metadata")
        if (metadata.findtext("{*}id") != PREFIX + component or metadata.findtext("{*}version") != version
                or metadata.findtext("{*}license") != "LICENSE" or not archive.read("LICENSE")):
            raise ValueError(f"Invalid package identity or license: {path}")
        check_dependencies(metadata, component, version)
        check_icon(archive, metadata)
        names = archive.namelist()
        if len(names) != len(set(name.casefold() for name in names)):
            raise ValueError(f"Duplicate archive entry in {path}")
        if component.startswith("Native."):
            rid = component.removeprefix("Native.")
            if rid not in VERSIONS["cef"]["distributions"] or any(
                    name.startswith("tools/") and not name.startswith(f"tools/{rid}/") for name in names):
                raise ValueError(f"Wrong native assets in {path}")
            if rid.startswith("win-"):
                package = next(p for p in VERSIONS["packages"] if p["id"] == "chromiumembeddedframework.runtime." + rid)
                expected = {f"tools/{rid}/subprocess/" + key.removeprefix(f"CEF/{rid}/").removeprefix(f"runtimes/{rid}/native/"): digest
                            for key, digest in package["ridAssets"][rid].items()}
                for file, digest in VERSIONS["cef"]["distributions"][rid]["bootstrapSha256"].items():
                    expected[f"tools/{rid}/bootstrap/{file}"] = digest
                for name, digest in expected.items():
                    with archive.open(name) as stream:
                        if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
                            raise ValueError(f"Native asset hash mismatch: {name}")
            if any(name.endswith(".dll") and name.startswith(("lib/", "ref/", "runtimes/")) for name in names):
                raise ValueError(f"Native package shadows managed assets: {path}")
            if f"buildTransitive/net8.0/{PREFIX}{component}.targets" not in names:
                raise ValueError(f"Missing deployment target for {rid}")
            if rid == "osx-arm64":
                with archive.open("tools/osx-arm64/bundle.tar") as stream, tarfile.open(fileobj=stream, mode="r|") as tar:
                    names = [entry.name for entry in tar]
            for notice in ("CEF-CREDITS.html", "CEF-LICENSE.txt", "CefSharp-LICENSE.txt"):
                if not any(name.endswith("/" + notice) for name in names):
                    raise ValueError(f"Missing {notice} in {path}")
        else:
            common = next(p for p in VERSIONS["packages"] if p["id"] == "CefSharp.Common.NETCore")
            locked = {key: value for package in VERSIONS["packages"]
                      for group in (package["sharedAssets"], *package["ridAssets"].values())
                      for key, value in group.items()}
            for name in names:
                if not name.endswith(".dll") or not name.startswith(("lib/", "ref/", "runtimes/")):
                    continue
                file = Path(name).name
                original = name.replace("net8.0", "net6.0")
                if component == "Common":
                    if name.startswith("runtimes/"):
                        expected = {assets[f"runtimes/{rid}/lib/net6.0/{file}"]
                                    for rid, assets in common["ridAssets"].items()}
                        if expected != {hashlib.sha256(archive.read(name)).hexdigest()}:
                            raise ValueError(f"Shared Common asset mismatch: {name}")
                        continue
                elif component == "Runtime":
                    if file == RUNTIME and hashlib.sha256(archive.read(name)).hexdigest() in locked.values():
                        raise ValueError(f"Official Runtime found in {path}")
                    continue
                elif component == "OffScreen" and "/net8.0/" in name:
                    continue
                if hashlib.sha256(archive.read(name)).hexdigest() != locked[original]:
                    raise ValueError(f"Unexpected upstream SHA256 in {path}: {name}")
