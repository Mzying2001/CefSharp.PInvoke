"""Build and compare native and managed ABI probes on the target OS."""

import argparse
import http.client
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request
import xml.etree.ElementTree as ET
import zipfile


REPO = Path(__file__).resolve().parents[2]
CORE_PROJECT = REPO / "src" / "Backend.Cef" / "Backend.Cef.csproj"
sys.path.insert(0, str(REPO / "tools" / "InteropGen"))
sys.dont_write_bytecode = True
from generate import TARGETS, generate, sha256


def host_rid():
    key = (platform.system(), platform.machine().lower())
    return {
        ("Windows", "amd64"): "win-x64",
        ("Windows", "arm64"): "win-arm64",
        ("Linux", "aarch64"): "linux-arm64",
        ("Linux", "x86_64"): "linux-x64",
        ("Darwin", "arm64"): "osx-arm64",
    }.get(key)


def target_dotnet(rid):
    if rid == "win-x86":
        return Path(os.getenv("DOTNET_ROOT_X86", Path(os.environ["ProgramFiles(x86)"]) / "dotnet")) / "dotnet.exe"
    return "dotnet"


def get_archive(rid, cef, cache):
    entry = cef["distributions"][rid]
    name = entry["fileName"]
    archive = cache / name
    legacy = REPO / "artifacts" / "p0" / "downloads" / name
    if not archive.is_file() and legacy.is_file():
        archive = legacy
    if not archive.is_file():
        cache.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(dir=cache) as temporary:
            download = Path(temporary) / name
            for attempt in range(1, 4):
                try:
                    with urllib.request.urlopen(entry["url"], timeout=120) as response, download.open("wb") as output:
                        shutil.copyfileobj(response, output)
                    verify_archive(download, entry)
                    break
                except (OSError, ValueError, http.client.HTTPException) as error:
                    if attempt == 3:
                        raise
                    print(f"CEF distribution download {attempt}/3 failed for {rid}: {error}", file=sys.stderr, flush=True)
                    time.sleep(attempt)
            download.replace(archive)

    verify_archive(archive, entry)
    return archive


def get_distribution(rid, cef, cache):
    entry = cef["distributions"][rid]
    name = entry["fileName"]
    archive = get_archive(rid, cef, cache)
    distribution = cache / entry["sha256"] / name.removesuffix(".tar.bz2")
    if distribution.is_dir():
        return distribution

    cache.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=cache) as temporary:
        if rid.startswith("win-"):
            with tarfile.open(archive) as content:
                content.extractall(temporary, filter="data")
        else:
            subprocess.run(["tar", "-xf", archive, "-C", temporary], check=True)
        try:
            Path(temporary).rename(distribution.parent)
        except OSError:
            if not distribution.is_dir():
                raise
    return distribution


def verify_archive(archive, entry):
    size = archive.stat().st_size
    if size != entry["size"]:
        raise ValueError(f"Unexpected size for {archive}: expected {entry['size']} bytes, got {size}")
    digest = sha256(archive)
    if digest != entry["sha256"]:
        raise ValueError(f"Unexpected SHA256 for {archive}: expected {entry['sha256']}, got {digest}")


def capture(command, **kwargs):
    return subprocess.check_output(command, encoding="utf-8", timeout=60, **kwargs)


def layout(output):
    entries = {}
    for row in output.splitlines():
        name, value = row.split("=", 1)
        if name in entries:
            raise ValueError(f"Duplicate layout entry {name}")
        entries[name] = int(value)
    return entries


def library_path(rid, directory):
    return directory / {
        "win": "libcef.dll",
        "linux": "libcef.so",
        "osx": "Chromium Embedded Framework.framework/Chromium Embedded Framework",
    }[rid.split("-")[0]]


def check_loading(command, directory, distribution, clang, link_flag, callback, rid):
    install_root = distribution / "Release"
    with tempfile.TemporaryDirectory(dir=directory) as temporary:
        alias = Path(temporary) / "原生库"
        if rid.startswith("win-"):
            env = dict(os.environ, CEF_PROBE_LINK=str(alias), CEF_PROBE_TARGET=str(install_root))
            subprocess.run(["pwsh", "-NoProfile", "-Command",
                            "New-Item -ErrorAction Stop -ItemType Junction -Path $env:CEF_PROBE_LINK "
                            "-Target $env:CEF_PROBE_TARGET | Out-Null"], env=env, check=True)
        else:
            alias.symlink_to(install_root, target_is_directory=True)
        library = library_path(rid, alias)
        if not library.is_file():
            raise ValueError(f"Missing locked CEF library: {library}")
        actual_path = capture([*command, "load", alias], cwd=directory).strip()
        if Path(actual_path) != library:
            raise ValueError(f"Unexpected CEF library: {actual_path}")

    failures = {}
    for name, expected in (
        ("missing-library", "OS rejected"),
        ("bad-image", "OS rejected"),
        ("wrong-architecture", "OS rejected"),
        ("missing-export", "Missing export 'cef_api_hash'"),
        ("wrong-hash", "hash 'wrong-hash-for-test'"),
    ):
        root = directory / name
        candidate = library_path(rid, root)
        candidate.parent.mkdir(parents=True, exist_ok=True)
        if name == "wrong-hash":
            subprocess.run([*clang, link_flag, REPO / "tools" / "AbiProbe" / "wrong_hash.c",
                            "-o", candidate], check=True)
        elif name == "missing-export":
            shutil.copyfile(callback, candidate)
        elif name == "bad-image":
            candidate.write_bytes(b"not a native binary")
        elif name == "wrong-architecture":
            target, options = {
                "win-x64": ("i686-pc-windows-msvc", ["-Xlinker", "/noentry"]),
                "linux-x64": ("i386-unknown-linux-gnu", ["-fPIC"]),
                "osx-arm64": ("x86_64-apple-darwin", ["-lSystem"]),
                "win-x86": ("x86_64-pc-windows-msvc", ["-Xlinker", "/noentry"]),
                "win-arm64": ("x86_64-pc-windows-msvc", ["-Xlinker", "/noentry"]),
                "linux-arm64": ("x86_64-unknown-linux-gnu", ["-fuse-ld=lld", "-fPIC"]),
            }[rid]
            subprocess.run([*clang, "-target", target, link_flag, "-nostdlib", *options,
                            REPO / "tools" / "AbiProbe" / "wrong_arch.c", "-o", candidate], check=True)
        result = subprocess.run([*command, "load", root], cwd=directory, capture_output=True,
                                encoding="utf-8", timeout=60)
        if (result.returncode != 1 or expected not in result.stderr or str(candidate) not in result.stderr
                or f"RID {rid}" not in result.stderr or "required CEF" not in result.stderr):
            raise ValueError(f"{rid} {name}: unexpected diagnostic {result.returncode}: {result.stderr}")
        failures[name] = {
            "exitCode": result.returncode,
            "diagnostic": result.stderr.strip(),
        }
    return {"library": actual_path, "strings": "passed", "failures": failures}


def pack_core(output, configuration, properties):
    feed = output / "feed"
    subprocess.run(["dotnet", "pack", CORE_PROJECT, "-c", configuration,
                    "-o", feed, *properties], check=True)
    print(feed)
    return feed


def check_package(output, configuration, properties, rid, distribution, cef):
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        run = Path(temporary)
        feed = pack_core(run, configuration, properties)
        package, = feed.glob("*.nupkg")
        frameworks = ("net8.0",)
        expected = {f"lib/{framework}/{name}" for framework in frameworks
                    for name in ("Backend.Cef.dll", "Backend.Cef.Interop.dll", "Backend.Cef.xml")}
        with zipfile.ZipFile(package) as content:
            assets = [name for name in content.namelist()
                      if name.endswith(".dll") or (name.startswith("lib/") and name.endswith(".xml"))]
            if sorted(assets) != sorted(expected):
                raise ValueError(f"Expected core package assets {sorted(expected)}, found {assets}")
            for framework in frameworks:
                doc = ET.fromstring(content.read(f"lib/{framework}/Backend.Cef.xml"))
                if doc.tag != "doc" or doc.findtext("assembly/name") != "Backend.Cef" or not doc.findall("members/member"):
                    raise ValueError(f"Invalid Backend.Cef documentation for {framework}")
        package_id = f"CefSharp.PInvoke.Core.{rid}"
        version = package.stem.removeprefix(f"{package_id}.")
        source = REPO / "tests" / "Integration" / "CoreSmoke"
        project = run / "smoke"
        project.mkdir()
        for name in ("CoreSmoke.csproj", "Program.cs"):
            shutil.copyfile(source / name, project / name)
        smoke = project / "CoreSmoke.csproj"
        options = [f"-p:CefRid={rid}", f"-p:CefCoreVersion={version}"]
        subprocess.run(["dotnet", "restore", smoke, "--source", feed, "--packages", run / "packages",
                        *options], check=True)
        assets_path = project / "obj" / "project.assets.json"
        assets = json.loads(assets_path.read_text(encoding="utf-8-sig"))
        packages = set(assets["libraries"])
        if packages != {f"{package_id}/{version}"}:
            raise ValueError(f"Unexpected core package dependencies: {packages}")
        publish = run / "publish"
        subprocess.run(["dotnet", "publish", smoke, "--no-restore", "-c", configuration, "-o", publish,
                        *options], check=True)
        result = json.loads(capture([target_dotnet(rid), publish / "CoreSmoke.dll", distribution / "Release"], cwd=publish))
        if (result["ApiVersion"] != cef["apiVersion"] or result["ApiHash"] != cef["distributions"][rid]["apiHash"]
                or result["Version"] != cef["version"].split("+", 1)[0] or not result["StringRoundTrip"]):
            raise ValueError(f"{rid}: unexpected package smoke result: {result}")
        result["package"] = package.name
        result["packageSha256"] = sha256(package)
        result["dependencies"] = sorted(packages)
        return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("rid", choices=TARGETS)
    parser.add_argument("--configuration", choices=("Debug", "Release"), default="Release")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--generate-only", action="store_true")
    mode.add_argument("--build-only", action="store_true")
    mode.add_argument("--pack-core", action="store_true")
    parser.add_argument("--distribution-cache", type=Path, default=REPO / "artifacts" / "cef-cache")
    parser.add_argument("--pack-output", type=Path, help="Parent directory for the core package feed")
    args = parser.parse_args()
    rid = args.rid
    if host_rid() != rid and (host_rid(), rid) != ("win-x64", "win-x86"):
        parser.error(f"{rid} requires a native runner, detected {host_rid()}")

    output = REPO / "artifacts" / rid
    output.mkdir(parents=True, exist_ok=True)
    report_path = output / "abi.json"
    if not (args.generate_only or args.build_only or args.pack_core):
        report_path.unlink(missing_ok=True)
    versions = json.loads((REPO / "eng" / "pinvoke" / "versions.lock.json").read_text(encoding="utf-8-sig"))
    cef = versions["cef"]
    dist = get_distribution(rid, cef, args.distribution_cache.resolve())
    generated = output / "generated"
    clang = generate(rid, cef, dist, generated)
    if args.generate_only:
        print(generated)
        return
    properties = ["--artifacts-path", output / "obj", f"-p:CefRid={rid}", f"-p:CefBindings={generated}"]
    if args.build_only:
        subprocess.run(["dotnet", "build", CORE_PROJECT, "-c", args.configuration, *properties], check=True)
        return
    if args.pack_core:
        pack_core(args.pack_output.resolve() if args.pack_output else output, args.configuration, properties)
        return
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        repeat = Path(temporary)
        generate(rid, cef, dist, repeat)
        for path in generated.iterdir():
            if path.is_file() and path.read_bytes() != (repeat / path.name).read_bytes():
                raise ValueError(f"Non-deterministic generation: {path.name}")

    binding_hash = sha256(generated / "Bindings.g.cs")
    baseline = json.loads((REPO / "tools" / "InteropGen" / "bindings.sha256.json").read_text(encoding="utf-8"))
    if rid not in baseline:
        raise ValueError(f"{rid} has no recorded managed binding digest.")
    if binding_hash != baseline[rid]:
        raise ValueError(f"{rid} managed bindings changed: expected {baseline[rid]}, generated {binding_hash}.")

    native = output / ("cef-layout.exe" if rid.startswith("win-") else "cef-layout")
    subprocess.run([*clang, "-I", REPO / "tools" / "InteropGen", generated / "layout.c", "-o", native], check=True)
    native_layout = layout(capture([native]))
    project = REPO / "tests" / "Abi" / "Abi.csproj"
    frameworks = ["net8.0"]
    managed_layouts = {}
    loading = {}
    for framework in frameworks:
        directory = output / "probe" / framework
        subprocess.run(["dotnet", "build", project, "-c", args.configuration, "-f", framework,
                        "-o", directory, *properties], check=True)
        name, flag = {
            "win": ("cef_abi_probe.dll", "-shared"),
            "linux": ("libcef_abi_probe.so", "-shared"),
            "osx": ("libcef_abi_probe.dylib", "-dynamiclib"),
        }[rid.split("-")[0]]
        callback = directory / name
        subprocess.run([*clang, flag, REPO / "tools" / "AbiProbe" / "callback.c",
                        "-o", callback], check=True)
        command = [target_dotnet(rid), directory / "Abi.dll"]
        actual = layout(capture([*command, callback], cwd=directory))
        architecture = rid.split("-")[1]
        width = actual.pop(f"process.{architecture.capitalize()}")
        if width != (4 if architecture == "x86" else 8):
            raise ValueError(f"Unexpected {rid} pointer size: {width}")
        mismatches = {name: (native_layout.get(name), actual.get(name))
                      for name in native_layout.keys() | actual.keys()
                      if native_layout.get(name) != actual.get(name)}
        if mismatches:
            raise ValueError(f"{rid} {framework} ABI differences (native, managed): {mismatches}")
        managed_layouts[framework] = actual
        loading[framework] = check_loading(command, directory, dist, clang, flag, callback, rid)

    smoke = check_package(output, args.configuration, properties, rid, dist, cef)
    report = {
        "rid": rid, "processArchitecture": architecture, "pointerSize": width,
        "hostRid": host_rid(), "os": platform.platform(), "upstreamCommit": versions["upstreamCommit"],
        "cefVersion": cef["version"], "apiVersion": cef["apiVersion"],
        "apiHash": cef["distributions"][rid]["apiHash"],
        "generation": json.loads((generated / "generation.json").read_text(encoding="utf-8")),
        "bindingsSha256": binding_hash,
        "native": native_layout, "managed": managed_layouts,
        "callbacks": "passed",
        "lifetime": "passed",
        "loading": loading,
        "packageSmoke": smoke,
    }
    report_path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(report_path)


if __name__ == "__main__":
    main()
