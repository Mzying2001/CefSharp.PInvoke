"""Build and compare native and managed ABI probes on the target OS."""

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request


REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "tools" / "InteropGen"))
sys.dont_write_bytecode = True
from generate import TARGETS, generate, sha256


def host_rid():
    key = (platform.system(), platform.machine().lower())
    return {
        ("Windows", "amd64"): "win-x64",
        ("Linux", "x86_64"): "linux-x64",
        ("Darwin", "arm64"): "osx-arm64",
    }.get(key)


def get_distribution(rid, cef, cache):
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
            with urllib.request.urlopen(entry["url"], timeout=120) as response, download.open("wb") as output:
                shutil.copyfileobj(response, output)
            verify_archive(download, entry)
            download.replace(archive)

    distribution = cache / entry["sha256"] / name.removesuffix(".tar.bz2")
    if distribution.is_dir():
        return distribution

    verify_archive(archive, entry)
    cache.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=cache) as temporary:
        if rid == "win-x64":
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
    if archive.stat().st_size != entry["size"] or sha256(archive) != entry["sha256"]:
        raise ValueError(f"Unexpected size or SHA256 for {archive}")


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
        "win-x64": "libcef.dll",
        "linux-x64": "libcef.so",
        "osx-arm64": "Chromium Embedded Framework.framework/Chromium Embedded Framework",
    }[rid]


def check_loading(command, directory, distribution, clang, link_flag, callback, rid):
    install_root = distribution / "Release"
    with tempfile.TemporaryDirectory(dir=directory) as temporary:
        alias = Path(temporary) / "原生库"
        if rid == "win-x64":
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
        ("missing-export", "Missing export 'cef_api_hash'"),
        ("wrong-hash", "987654, hash 'wrong-hash-for-test'"),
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


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("rid", choices=TARGETS)
    parser.add_argument("--configuration", choices=("Debug", "Release"), default="Release")
    parser.add_argument("--generate-only", action="store_true")
    parser.add_argument("--distribution-cache", type=Path, default=REPO / "artifacts" / "cef-cache")
    args = parser.parse_args()
    rid = args.rid
    if host_rid() != rid:
        parser.error(f"{rid} requires a native runner, detected {host_rid()}")

    output = REPO / "artifacts" / rid
    output.mkdir(parents=True, exist_ok=True)
    report_path = output / "abi.json"
    if not args.generate_only:
        report_path.unlink(missing_ok=True)
    versions = json.loads((REPO / "eng" / "pinvoke" / "versions.lock.json").read_text(encoding="utf-8-sig"))
    cef = versions["cef"]
    dist = get_distribution(rid, cef, args.distribution_cache.resolve())
    generated = output / "generated"
    clang = generate(rid, cef, dist, generated)
    if args.generate_only:
        print(generated)
        return
    with tempfile.TemporaryDirectory(dir=output) as temporary:
        repeat = Path(temporary)
        generate(rid, cef, dist, repeat)
        for path in generated.iterdir():
            if path.is_file() and path.read_bytes() != (repeat / path.name).read_bytes():
                raise ValueError(f"Non-deterministic generation: {path.name}")

    native = output / ("cef-layout.exe" if rid == "win-x64" else "cef-layout")
    subprocess.run([*clang, "-I", REPO / "tools" / "InteropGen", generated / "layout.c", "-o", native], check=True)
    native_layout = layout(capture([native]))
    project = REPO / "tests" / "Abi" / "Abi.csproj"
    frameworks = ["net8.0", "net462"] if rid == "win-x64" else ["net8.0"]
    managed_layouts = {}
    loading = {}
    for framework in frameworks:
        directory = output / "probe" / framework
        subprocess.run(["dotnet", "build", project, "-c", args.configuration, "-f", framework,
                        "-o", directory, "--artifacts-path", output / "obj",
                        f"-p:CefRid={rid}", f"-p:CefBindings={generated}"], check=True)
        name, flag = {
            "win-x64": ("cef_abi_probe.dll", "-shared"),
            "linux-x64": ("libcef_abi_probe.so", "-shared"),
            "osx-arm64": ("libcef_abi_probe.dylib", "-dynamiclib"),
        }[rid]
        callback = directory / name
        subprocess.run([*clang, flag, REPO / "tools" / "AbiProbe" / "callback.c",
                        "-o", callback], check=True)
        command = [directory / "Abi.exe"] if framework == "net462" else ["dotnet", directory / "Abi.dll"]
        actual = layout(capture([*command, callback], cwd=directory))
        mismatches = {name: (native_layout.get(name), actual.get(name))
                      for name in native_layout.keys() | actual.keys()
                      if native_layout.get(name) != actual.get(name)}
        if mismatches:
            raise ValueError(f"{rid} {framework} ABI differences (native, managed): {mismatches}")
        managed_layouts[framework] = actual
        loading[framework] = check_loading(command, directory, dist, clang, flag, callback, rid)

    report = {
        "rid": rid, "os": platform.platform(), "upstreamCommit": versions["upstreamCommit"],
        "cefVersion": cef["version"], "apiVersion": cef["apiVersion"],
        "apiHash": cef["distributions"][rid]["apiHash"],
        "generation": json.loads((generated / "generation.json").read_text(encoding="utf-8")),
        "bindingsSha256": sha256(generated / "Bindings.g.cs"),
        "native": native_layout, "managed": managed_layouts,
        "callbacks": "passed",
        "lifetime": "passed",
        "loading": loading,
    }
    report_path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    print(report_path)


if __name__ == "__main__":
    main()
