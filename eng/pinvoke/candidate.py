"""Stage and validate native runner outputs for a single NuGet feed."""

import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import tarfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile

from native_payload import BACKEND, CONTRACT, REPO, contract_files, mac_payload, sha256, stage_linux
from package_contract import PACKAGE_ICON, check_icon
from product_version import product_version, version_base
from verify import get_distribution, host_rid

LOCK = REPO / "eng/pinvoke/versions.lock.json"
VERSIONS = json.loads(LOCK.read_text(encoding="utf-8-sig"))
PREFIX = "CefSharp.PInvoke."
RIDS = tuple(VERSIONS["cef"]["distributions"])
RUNTIME = "CefSharp.Core.Runtime.dll"
BRIDGE = "CefSharp.BrowserSubprocess.Core.dll"
CONTROL = "CefSharp.OffScreen.dll"


def identity(version, configuration):
    return dict(commit=subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip(),
                version=version, configuration=configuration, lock=hashlib.sha256(LOCK.read_text(encoding="utf-8").encode()).hexdigest())


def files(root):
    return {path.relative_to(root).as_posix(): sha256(path) for path in sorted(root.rglob("*"))
            if path.is_file() and path != root / "manifest.json"}


def pack_native(run, rid, version, configuration, common):
    native = get_distribution(rid, VERSIONS["cef"], REPO / "artifacts/cef-cache")
    stage = run / "stage"
    tools = stage / "tools" / rid
    licenses = tools / "licenses" if rid.startswith("linux-") else run / "licenses"
    tools.mkdir(parents=True)
    licenses.mkdir(parents=True)
    shutil.copy2(common / "LICENSE", stage)
    shutil.copy2(common / "LICENSE", licenses / "CefSharp-LICENSE.txt")
    shutil.copy2(native / "LICENSE.txt", licenses / "CEF-LICENSE.txt")
    shutil.copy2(native / "CREDITS.html", licenses / "CEF-CREDITS.html")
    if rid.startswith("linux-"):
        stage_linux(native, tools, configuration, run / "generated")
        original, packaged = native / "Release/libcef.so", tools / "libcef.so"
        for flag in ("--dyn-syms", "--notes"):
            before, after = (subprocess.check_output(["readelf", "--wide", flag, path]) for path in (original, packaged))
            if not before or before != after:
                raise ValueError(f"libcef.so {flag} changed during packaging")
        origin = dict(distribution=VERSIONS["cef"]["distributions"][rid]["fileName"],
                      distributionSha256=VERSIONS["cef"]["distributions"][rid]["sha256"],
                      member="Release/libcef.so", originalSha256=sha256(original), packagedSha256=sha256(packaged),
                      operation="objcopy --strip-debug" if configuration == "Release" else "copy")
        (tools / "native-origin.json").write_text(json.dumps(origin, indent=2) + "\n")
    else:
        helper = run / "helper"
        subprocess.run(["dotnet", "publish", REPO / "src/Backend.Subprocess", "-c", configuration, "-o", helper,
                        "--artifacts-path", run / "helper-build", f"-p:CefRid={rid}",
                        f"-p:CefBindings={REPO / 'artifacts' / rid / 'generated'}",
                        "--self-contained", "true", "-p:PublishSingleFile=true", "-p:DebugType=embedded"], check=True)
        mac_payload(run, native, helper, tools)
    subprocess.run(["dotnet", "pack", REPO / "packaging/Native/Native.Package.csproj", "-c", configuration,
                    "-o", run / "feed", "--artifacts-path", run / "pack-build", f"-p:CefRid={rid}",
                    f"-p:PackageStage={stage}", f"-p:CefSharpPInvokePackageVersion={version}"], check=True)


def stage(rid, version, configuration, run):
    if rid not in RIDS or (rid != host_rid() and (host_rid(), rid) != ("win-x64", "win-x86")):
        raise ValueError(f"Cannot stage {rid} on {host_rid()}")
    run.mkdir(parents=True, exist_ok=True)
    common = contract_files(run, VERSIONS)
    if not rid.startswith("win-"):
        pack_native(run, rid, version, configuration, common)
    output = run / rid
    output.mkdir()
    release = REPO / "artifacts/runtime" / rid / configuration
    runtime = release / "runtime"
    for name in (*BACKEND, RUNTIME, "CefSharp.Core.Runtime.xml", "Backend.Cef.xml"):
        shutil.copy2(runtime / name, output)
    if not rid.startswith("win-"):
        shutil.copy2(runtime / BRIDGE, output)
    for name in CONTRACT:
        shutil.copy2(common / name, output)
    if rid.startswith("win-"):
        ref = output / "ref"
        ref.mkdir()
        shutil.copy2(runtime / "build/obj/CefSharp.Runtime" / configuration.lower() / "ref" / RUNTIME, ref)
        for name in (CONTROL, "CefSharp.OffScreen.xml", "CefSharp.OffScreen.LICENSE", "NOTICE.md"):
            shutil.copy2(release / "offscreen" / name, ref)
        inputs = REPO / "artifacts/runtime/netcore"
        for name in (*CONTRACT, CONTROL, "CefSharp.Wpf.dll", "CefSharp.WinForms.dll"):
            shutil.copy2(inputs / name, ref / ("desktop-" + name))
        for name in (CONTROL, "CefSharp.Wpf.dll", "CefSharp.WinForms.dll", "LICENSE"):
            shutil.copy2(inputs / "implementations" / name, ref / ("lib-" + name))
        subprocess.run(["dotnet", "publish", REPO / "packaging/PackageGuard", "-c", configuration,
                        "-o", ref / "guard", "--artifacts-path", run / "guard-build", "-p:DebugType=embedded"], check=True)
    shutil.copy2(run / "feed" / f"{PREFIX}Native.{rid}.{version}.nupkg", output)
    manifest = dict(**identity(version, configuration), rid=rid, files=files(output))
    (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
    print(f"Staged {rid}: {output}")


def read_inputs(root, version, configuration):
    expected = identity(version, configuration)
    inputs = {}
    if version != product_version(VERSIONS) and not version.startswith(version_base(VERSIONS) + "-candidate."):
        raise ValueError("Expected the locked product version or a matching candidate")
    for path in root.rglob("manifest.json"):
        manifest = json.loads(path.read_text(encoding="utf-8"))
        rid = manifest["rid"]
        if rid not in RIDS or rid in inputs:
            raise ValueError(f"Duplicate or unexpected RID: {rid}")
        if any(manifest[key] != value for key, value in expected.items()):
            raise ValueError(f"Mixed candidate inputs: {path}")
        if manifest["files"] != files(path.parent):
            raise ValueError(f"Payload hash mismatch: {path}")
        inputs[rid] = path.parent
    if set(inputs) != set(RIDS):
        raise ValueError(f"Missing inputs: {set(RIDS) - inputs.keys()}")
    return inputs


def verify_surfaces(inputs, work, anchor):
    profile = REPO / "contracts" / VERSIONS["contractProfile"]
    expected = (profile / "CefSharp.Core.Runtime.txt").read_text().splitlines()
    for name, source in [*inputs.items(), ("ref", inputs[anchor] / "ref")]:
        folder = work / name
        folder.mkdir()
        shutil.copy2(source / RUNTIME, folder)
        if name != "ref":
            shutil.copy2(source / "Backend.Ipc.dll", folder)
        subprocess.run(["dotnet", "run", "--project", REPO / "tools/ContractExtractor", "-c", "Release",
                        "--", "--surface", folder], check=True)
        if (folder / "CefSharp.Core.Runtime.txt").read_text().splitlines() != expected:
            raise ValueError(f"Runtime surface mismatch: {name}")
        if name != "ref" and f"protocol {VERSIONS['helperProtocolVersion']}" not in (
                folder / "Backend.Ipc.txt").read_text().splitlines():
            raise ValueError(f"IPC protocol mismatch: {name}")


def emit(feed, work, component, version, payload, dependencies, frameworks=None):
    package = PREFIX + component
    spec = ET.Element("package")
    metadata = ET.SubElement(spec, "metadata")
    for key, value in {"id": package, "version": version, "authors": "CefSharp.PInvoke",
                       "description": f"{component} for CefSharp P/Invoke on .NET 8."}.items():
        ET.SubElement(metadata, key).text = value
    ET.SubElement(metadata, "license", type="file").text = "LICENSE"
    ET.SubElement(metadata, "icon").text = PACKAGE_ICON.name
    payload = {**payload, PACKAGE_ICON.name: PACKAGE_ICON}
    deps = ET.SubElement(metadata, "dependencies")
    for tfm, required in dependencies.items():
        group = ET.SubElement(deps, "group", targetFramework=tfm)
        for target in required:
            ET.SubElement(group, "dependency", id=PREFIX + target, version=f"[{version}]")
    if frameworks:
        refs = ET.SubElement(metadata, "frameworkReferences")
        for tfm, framework in frameworks.items():
            group = ET.SubElement(refs, "group", targetFramework=tfm)
            ET.SubElement(group, "frameworkReference", name=framework)
    assets = ET.SubElement(spec, "files")
    for target, source in payload.items():
        ET.SubElement(assets, "file", src=str(source.resolve(strict=True)), target=target)
    nuspec = work / f"{package}.nuspec"
    ET.ElementTree(spec).write(nuspec, encoding="utf-8", xml_declaration=True)
    subprocess.run(["dotnet", "pack", REPO / "packaging/Native/Native.Package.csproj", "-c", "Release",
                    "-o", feed, f"-p:NuspecFile={nuspec}", f"-p:PackageVersion={version}",
                    f"-p:BaseIntermediateOutputPath={work / 'obj'}/"], check=True)
    with ZipFile(feed / f"{package}.{version}.nupkg") as archive:
        actual = {name for name in archive.namelist() if not name.startswith(("_rels/", "package/services/"))
                  and name not in ("[Content_Types].xml", f"{package}.nuspec")}
        if actual != set(payload):
            raise ValueError(f"Incorrect {component} assets: {actual ^ payload.keys()}")
        for name, source in payload.items():
            if hashlib.sha256(archive.read(name)).hexdigest() != sha256(source):
                raise ValueError(f"Incorrect {component} asset: {name}")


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
            locked = {key: value for package in VERSIONS["packages"] for key, value in (package["sharedAssets"] | package["ridAssets"].get("win-x64", {})).items()}
            for name in names:
                if not name.endswith(".dll") or not name.startswith(("lib/", "ref/", "runtimes/")):
                    continue
                file = Path(name).name
                original = name.replace("net8.0", "net6.0")
                if component == "Common":
                    if name.startswith("runtimes/"):
                        expected = {assets[f"runtimes/{rid}/lib/net6.0/{file}"]
                                    for rid, assets in VERSIONS["packages"][0]["ridAssets"].items()}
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
                    raise ValueError(f"Unexpected upstream hash in {path}: {name}")


def validate_feed(feed, manifest, required_rids=RIDS):
    contract = json.loads(manifest.read_text(encoding="utf-8-sig"))
    version = contract["packageVersion"]
    required = {f"{PREFIX}{name}.{version}.nupkg" for name in
                ("Common", "Runtime", "OffScreen", "WinForms", "Wpf", *("Native." + rid for rid in required_rids))}
    if (contract["status"] != "passed" or contract["profile"] != VERSIONS["contractProfile"]
            or contract["helperProtocolVersion"] != VERSIONS["helperProtocolVersion"]
            or sorted(contract["rids"]) != sorted(required_rids) or set(contract["packages"]) != required
            or {p.name: sha256(p) for p in feed.glob("*.nupkg")} != contract["packages"]):
        raise ValueError("Candidate package set or SHA256 mismatch")
    return version


def assemble(root, output, version, configuration, local=None):
    anchor = local or "win-x64"
    if local and (local not in RIDS or not local.startswith("win-")):
        raise ValueError("Local assembly requires one Windows RID")
    inputs = {local: root / local} if local else read_inputs(root, version, configuration)
    feed = output / "feed"
    feed.mkdir(parents=True, exist_ok=bool(local))
    with tempfile.TemporaryDirectory() as temporary:
        work = Path(temporary)
        verify_surfaces(inputs, work, anchor)
        ref = inputs[anchor] / "ref"
        desktop, console = "net8.0-windows7.0", "net8.0"
        windows = REPO / "packaging/Windows"
        common = {"LICENSE": ref / "lib-LICENSE", "lib/net8.0/_._": windows / "_._",
                  f"buildTransitive/net8.0/{PREFIX}Common.targets": windows / "Common.targets"}
        for path in (ref / "guard").iterdir():
            common["tools/guard/" + path.name] = path
        for name in CONTRACT:
            common["ref/net8.0/" + name] = ref / ("desktop-" + name)
        runtime = {"LICENSE": ref / "lib-LICENSE", "lib/net8.0/_._": windows / "_._",
                   "ref/net8.0/" + RUNTIME: ref / RUNTIME}
        for rid, source in inputs.items():
            native = f"{PREFIX}Native.{rid}.{version}.nupkg"
            shutil.copy2(source / native, feed)
            folder = f"runtimes/{rid}/lib/net8.0/"
            for name in CONTRACT:
                common[folder + name] = source / name
            if not rid.startswith("win-"):
                runtime[folder + BRIDGE] = source / BRIDGE
            for name in (RUNTIME, *BACKEND, "CefSharp.Core.Runtime.xml", "Backend.Cef.xml"):
                runtime[folder + name] = source / name
        emit(feed, work, "Runtime", version, runtime, {console: []})
        emit(feed, work, "Common", version, common, {console: ["Runtime"]})
        for component in ("Wpf", "WinForms", "OffScreen"):
            name = f"CefSharp.{component}.dll"
            payload = {"LICENSE": ref / "lib-LICENSE", f"ref/{desktop}/{name}": ref / ("desktop-" + name),
                       f"lib/{desktop}/{name}": ref / ("lib-" + name)}
            deps = {desktop: ["Common"]}
            frameworks = {desktop: "Microsoft.WindowsDesktop.App." + ("WPF" if component == "Wpf" else "WindowsForms")}
            if component == "OffScreen":
                deps[console] = ["Common"]
                for group in ("ref", "lib"):
                    payload[f"{group}/{console}/{CONTROL}"] = ref / CONTROL
                    payload[f"{group}/{console}/CefSharp.OffScreen.xml"] = ref / "CefSharp.OffScreen.xml"
                payload["CefSharp.OffScreen.LICENSE"] = ref / "CefSharp.OffScreen.LICENSE"
                payload["NOTICE.md"] = ref / "NOTICE.md"
            emit(feed, work, component, version, payload, deps, frameworks)
    for archive in feed.glob("*.nupkg"):
        component = archive.name.removeprefix(PREFIX).removesuffix(f".{version}.nupkg")
        check_archive(archive, component, version)
    report = dict(**identity(version, configuration), status="passed", packageVersion=version, rid=anchor,
                  rids=list(inputs), profile=VERSIONS["contractProfile"], packages=files(feed),
                  helperProtocolVersion=VERSIONS["helperProtocolVersion"],
                  assemblies={path.name: sha256(path) for path in inputs[anchor].glob("*.dll")},
                  runtimeHashes={rid: sha256(source / RUNTIME) for rid, source in inputs.items()})
    if len(report["packages"]) != 5 + len(inputs):
        raise ValueError("Unexpected compatibility package count")
    manifest = output / "package-contract.json"
    manifest.write_text(json.dumps(report, indent=2) + "\n")
    validate_feed(feed, manifest, tuple(inputs))


if __name__ == "__main__":
    if sys.argv[1] == "stage":
        stage(*sys.argv[2:5], Path(sys.argv[5]))
    elif sys.argv[1] == "local":
        assemble(Path(sys.argv[5]), Path(sys.argv[5]), sys.argv[3], sys.argv[4], sys.argv[2])
    elif sys.argv[1] == "assemble":
        assemble(Path(sys.argv[2]), Path(sys.argv[3]), sys.argv[4], sys.argv[5])
    else:
        raise SystemExit("Expected stage or assemble")
