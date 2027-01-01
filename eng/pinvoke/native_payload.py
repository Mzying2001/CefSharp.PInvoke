"""Prepare locked Common files and platform-specific native payloads."""

import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import urllib.request
import zipfile

from package_inputs import REPO
from verify import sha256

BACKEND = ("Backend.Cef.dll", "Backend.Cef.Interop.dll", "Backend.Platform.dll", "Backend.Ipc.dll",
           "Backend.Renderer.dll")
CONTRACT = ("CefSharp.Core.dll", "CefSharp.dll")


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
            if sha256(output / name) != entry["ridAssets"]["win-x64"][member]:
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


def stage_linux(native, tools, configuration, generated):
    helper = tools / "Backend.Subprocess"
    linux_renderer(native, helper, generated)
    machine = {"linux-x64": "Advanced Micro Devices X86-64", "linux-arm64": "AArch64"}[tools.name]
    headers = subprocess.check_output(["readelf", "-W", "-h", "-l", "-d", helper], text=True,
                                      env=dict(os.environ, LC_ALL="C"))
    for required in (machine, "DYN", "GNU_RELRO", "NOW", "Shared library: [libcef.so]", "[$ORIGIN]"):
        if required not in headers:
            raise ValueError(f"{helper}: missing ELF property {required}")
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
