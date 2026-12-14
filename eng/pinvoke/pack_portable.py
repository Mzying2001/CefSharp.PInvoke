"""Build the RID-specific OffScreen package from a verified CEF archive and CefSharp contract."""

import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import urllib.request
import uuid
import zipfile

from package_contract import verify as verify_contract
from package_inputs import REPO, get_archive
from verify import generate, host_rid, sha256

PORTABLE = REPO / "packaging/Portable"
BACKEND = ("Backend.Cef.dll", "Backend.Cef.Interop.dll", "Backend.Platform.dll", "Backend.Ipc.dll",
           "Backend.Renderer.dll")
CONTRACT = ("CefSharp.Core.dll", "CefSharp.dll")
FACADE = "CefSharp.OffScreen.Portable.dll"


def contract_files(run, versions):
    entry = next(item for item in versions["packages"] if item["id"] == "CefSharp.Common.NETCore")
    output = run / "contract"
    output.mkdir()
    filename = f"cefsharp.common.netcore.{entry['version']}.nupkg"
    cache = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
    archive = cache / "cefsharp.common.netcore" / entry["version"] / filename
    if not archive.is_file():
        archive = REPO / "artifacts/runtime/netcore" / filename
    if not archive.is_file():
        archive = output / filename
        with urllib.request.urlopen(entry["url"], timeout=120) as response, archive.open("wb") as stream:
            shutil.copyfileobj(response, stream)
    if sha256(archive) != entry["sha256"]:
        raise ValueError(f"CefSharp.Common package hash mismatch: {archive}")
    with zipfile.ZipFile(archive) as contents:
        for name in CONTRACT:
            member = f"runtimes/win-x64/lib/net6.0/{name}"
            (output / name).write_bytes(contents.read(member))
            if sha256(output / name) != entry["winX64Assets"][member]:
                raise ValueError(f"Contract hash mismatch: {member}")
        (output / "LICENSE").write_bytes(contents.read("LICENSE"))
    return output


def linux_renderer(native, output, generated):
    source = REPO / "src/Backend.Renderer/Native"
    generated.mkdir(parents=True, exist_ok=True)
    subprocess.run([sys.executable, "-B", source / "embed.py", generated / "Scripts.h"], check=True)
    subprocess.run(["clang++", "-std=c++17", "-O2", "-fPIE", "-pie", "-Wl,-z,relro,-z,now",
                    "-I", native, "-I", generated, source / "Renderer.cpp", "-L", native / "Release",
                    "-lcef", "-Wl,-rpath,$ORIGIN", "-o", output], check=True)


def linux_payload(native, helper, runtime, tools, configuration):
    # The renderer cannot depend on DLLs embedded in the consumer or a machine-wide runtime.
    build = next((helper.parent / "build/bin/Backend.Subprocess").glob("*/Backend.Subprocess.dll")).parent
    for name in BACKEND:
        if sha256(runtime / name) != sha256(build / name):
            raise ValueError(f"Inconsistent helper and browser build: {name}")
    stage_linux(native, tools, configuration, helper.parent / "generated")


def stage_linux(native, tools, configuration, generated):
    linux_renderer(native, tools / "Backend.Subprocess", generated)
    # The locked Linux build includes DWARF data larger than the NuGet.org upload limit.
    original, packaged = native / "Release/libcef.so", tools / "libcef.so"
    if configuration == "Release":
        subprocess.run(["objcopy", "--strip-debug", original, packaged], check=True)
    else:
        shutil.copy2(original, packaged)
    for name in ("chrome-sandbox", "libvk_swiftshader.so", "libvulkan.so.1",
                 "v8_context_snapshot.bin", "vk_swiftshader_icd.json"):
        shutil.copy2(native / "Release" / name, tools)
    resources = native / "Resources"
    for name in ("chrome_100_percent.pak", "chrome_200_percent.pak", "icudtl.dat", "resources.pak"):
        shutil.copy2(resources / name, tools)
    shutil.copytree(resources / "locales", tools / "locales")


def mac_payload(run, native, helper, tools):
    bridge = run / "libBackend.AppKit.dylib"
    subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-dynamiclib", "-framework", "AppKit",
                    "-I", native, REPO / "src/Backend.Platform/MacAppKit.mm", "-o", bridge], check=True)
    # Preserve executable bits and framework symlinks across NuGet extraction.
    framework = "Release/Chromium Embedded Framework.framework"
    with tarfile.open(tools / "bundle.tar", "w") as archive:
        archive.add(native / framework, framework)
        archive.add(bridge, bridge.name)
        archive.add(helper, "helper")
        archive.add(run / "licenses", "licenses")
    shutil.copy2(REPO / "packaging/Native/osx-arm64/bundle.py", tools)


def pack(run, rid, configuration):
    if rid != host_rid():
        raise ValueError(f"Packaging {rid} requires a matching host, got {host_rid()}")
    versions = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
    version = subprocess.check_output(["dotnet", "msbuild", REPO / "src/CefSharp.Runtime/CefSharp.Runtime.csproj",
                                       "-nologo", "-getProperty:Version"], text=True).strip()
    run.mkdir(parents=True, exist_ok=True)
    stage, feed = run / "stage", run / "feed"
    stage.mkdir()
    feed.mkdir()
    print(f"Packaging {rid} in {run}", flush=True)
    contract = contract_files(run, versions)
    archive = get_archive(rid, versions["cef"], REPO / "artifacts/cef-cache")
    subprocess.run(["tar", "-xf", archive, "-C", run], check=True)
    native = run / archive.name.removesuffix(".tar.bz2")
    generated = run / "generated"
    generate(rid, versions["cef"], native, generated)
    main, helper = run / "host", run / "helper"
    for project, output in (("OffScreen.Portable", main), ("Backend.Subprocess", helper)):
        options = ["--self-contained", "true", "-p:PublishSingleFile=true"] if output == helper else []
        if rid == "linux-x64" and output == main:
            options.append("-p:CefNativeChild=true")
        subprocess.run(["dotnet", "publish", REPO / "src" / project, "-c", configuration, "-o", output,
                        "--artifacts-path", run / "build", f"-p:CefRid={rid}", f"-p:CefBindings={generated}",
                        f"-p:CefSharpRuntimeInputs={contract}", "-p:DebugType=embedded", *options], check=True)

    ref, runtime, tools = stage / "lib/net8.0", stage / f"runtimes/{rid}/lib/net8.0", stage / "tools" / rid
    licenses = tools / "licenses" if rid == "linux-x64" else run / "licenses"
    for directory in (ref, runtime, tools, licenses):
        directory.mkdir(parents=True)
    for name in (*CONTRACT, FACADE):
        source = main if name == FACADE else contract
        shutil.copy2(source / name, ref)
        shutil.copy2(source / name, runtime)
    for name in BACKEND:
        shutil.copy2(main / name, runtime)
    facade_docs = main / Path(FACADE).with_suffix(".xml")
    shutil.copy2(facade_docs, ref)
    shutil.copy2(facade_docs, runtime)
    shutil.copy2(main / "Backend.Cef.xml", runtime)
    shutil.copy2(contract / "LICENSE", stage)
    shutil.copy2(contract / "LICENSE", licenses / "CefSharp-LICENSE.txt")
    shutil.copy2(native / "LICENSE.txt", licenses / "CEF-LICENSE.txt")
    shutil.copy2(native / "CREDITS.html", licenses / "CEF-CREDITS.html")
    if rid == "linux-x64":
        linux_payload(native, helper, runtime, tools, configuration)
        origin = dict(distribution=archive.name, distributionSha256=versions["cef"]["distributions"][rid]["sha256"],
                      member="Release/libcef.so", originalSha256=sha256(native / "Release/libcef.so"),
                      operation="objcopy --strip-debug" if configuration == "Release" else "copy",
                      packagedSha256=sha256(tools / "libcef.so"))
        (run / "native-origin.json").write_text(json.dumps(origin, indent=2) + "\n")
    else:
        mac_payload(run, native, helper, tools)
    subprocess.run(["dotnet", "publish", REPO / "packaging/PackageGuard", "-c", configuration,
                    "-o", stage / "tools/guard", "--artifacts-path", run / "guard-build",
                    "-p:DebugType=embedded"], check=True)
    subprocess.run(["dotnet", "pack", PORTABLE / "Portable.Package.csproj", "-c", configuration, "-o", feed,
                    "--artifacts-path", run / "pack-build", f"-p:CefRid={rid}", f"-p:PackageStage={stage}",
                    f"-p:CefSharpPInvokePackageVersion={version}"], check=True)
    verify_contract(feed, rid, version)
    print(f"Portable packages: {feed}", flush=True)
    return version


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=("linux-x64", "osx-arm64"))
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    root = args.output or REPO / "artifacts/runtime" / args.rid / "pack" / uuid.uuid4().hex
    pack(root.resolve(), args.rid, args.configuration)
