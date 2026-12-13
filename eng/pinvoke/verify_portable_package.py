"""Restore a single local package into a .NET 8 consumer and observe the published browser."""

import argparse
from functools import partial
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import tempfile
import subprocess
import sys
import threading
import uuid
import zipfile

from pack_portable import BACKEND, CONTRACT, FACADE, PORTABLE, REPO, host_rid, pack, sha256
from verify_linux_integration import PROJECT, case

APP = "PortableOffScreenSmoke"


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def check_package(run, package, rid, package_id):
    stage = run / "stage"
    expected = {path.relative_to(stage).as_posix(): path for path in stage.rglob("*") if path.is_file()}
    expected[f"buildTransitive/net8.0/{package_id}.targets"] = PORTABLE / f"{rid}.targets"
    with zipfile.ZipFile(package) as archive:
        members = [name for name in archive.namelist() if not name.startswith(("_rels/", "package/services/metadata/"))
                   and name not in ("[Content_Types].xml", f"{package_id}.nuspec")]
        if sorted(members) != sorted(expected):
            raise ValueError(f"Unexpected package payload: {set(members) ^ expected.keys()}")
    return expected


def check_linux_library(run, published):
    origin = read(run / "native-origin.json")
    original = run / origin["distribution"].removesuffix(".tar.bz2") / origin["member"]
    if sha256(original) != origin["originalSha256"] or sha256(published) != origin["packagedSha256"]:
        raise ValueError("Linux CEF provenance mismatch")
    for flag in ("--dyn-syms", "--notes"):
        before, after = (subprocess.check_output(["readelf", "--wide", flag, path]) for path in (original, published))
        if not before or before != after:
            raise ValueError(f"Linux CEF {flag} changed during packaging")
    return origin


def exercise(run, app, rid, single, standalone):
    working = app.parents[3] / "工作 目录" if rid == "osx-arm64" else app.parent.parent / "工作 目录"
    working.mkdir()
    env = {}
    if standalone:
        for key in ("DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64"):
            env[key] = str(working)
        env["DOTNET_MULTILEVEL_LOOKUP"] = "0"
    options = dict(working_directory=working, environment=env)
    sys.path.insert(0, str(PROJECT))
    from fixture_server import FixtureHandler
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(FixtureHandler, directory=PROJECT / "fixture")) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        url = f"http://127.0.0.1:{server.server_port}/index.html"
        try:
            if rid == "linux-x64":
                result = case(run, app.parent, url, "portable", "portable", None, [], require_sandbox=True, **options)
            else:
                from verify_macos_integration import run_case
                result = run_case(run, app, url, "portable-app", name="portable", **options)
        finally:
            server.shutdown()
    (run / "processes.json").write_text(json.dumps(result, indent=2) + "\n")
    if result["outcome"] != "Passed" or result["forcedCleanup"]:
        raise ValueError(f"Packaged browser failed: {result.get('error')}")
    modules = read(run / "portable/modules.json")
    images = {Path(path).resolve() for path in modules["images"]}
    home = app.parent
    expected = {home / "libcef.so"} if rid == "linux-x64" else {
        home / "libBackend.AppKit.dylib",
        (home.parent / "Frameworks/Chromium Embedded Framework.framework/Chromium Embedded Framework").resolve()}
    if images != expected:
        raise ValueError(f"Incorrect loaded native images: {images} vs {expected}")
    loaded = {row["identity"].split(",")[0] + ".dll": row["path"] for row in modules["assemblies"]}
    if not {FACADE, *CONTRACT} <= loaded.keys() <= {FACADE, *CONTRACT, *BACKEND}:
        raise ValueError(f"Unexpected managed assemblies: {loaded}")
    for name, path in loaded.items():
        if (single and path) or (not single and Path(path).resolve() != (home / name).resolve()):
            raise ValueError(f"Unexpected assembly location for {name}: {path}")
    if standalone and modules["coreLibrary"] and not Path(modules["coreLibrary"]).resolve().is_relative_to(home.parent):
        raise ValueError(f"Loaded shared framework: {modules['coreLibrary']}")
    return modules


def verify(run, rid, version, full=True):
    package_id = f"CefSharp.PInvoke.OffScreen.Portable.{rid}"
    key = f"{package_id}/{version}"
    package = run / f"feed/{package_id}.{version}.nupkg"
    if package.stat().st_size > 250_000_000:
        raise ValueError(f"Package exceeds the NuGet.org upload budget: {package.stat().st_size} bytes")
    expected = check_package(run, package, rid, package_id)
    config = run / "NuGet.Config"
    config.write_text("""<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./feed" />
    <add key="sdk" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="CefSharp.PInvoke.*" /></packageSource>
    <packageSource key="sdk"><package pattern="Microsoft.*" /></packageSource>
  </packageSourceMapping>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
</configuration>""")
    modes = [("framework", False, False)]
    if full:
        # Keep the default publish tree just long enough for the final fault checks.
        modes[:0] = [("framework-single", True, False), ("self-contained", False, True),
                     ("self-contained-single", True, True)]
    reports = []
    for mode, single, standalone in modes:
        evidence = run if mode == "framework" else run / mode
        evidence.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory() as temp:
            workspace = Path(temp).resolve()
            reports.append(verify_deployment(run, evidence, workspace, rid, version, key, package, expected,
                                             config, mode, single, standalone))
            (run / "deployment-report.json").write_text(json.dumps(reports, indent=2) + "\n")
            if full and mode == "framework":
                subprocess.run([sys.executable, "-B", REPO / "tests/Packaging/verify_failures.py",
                                run, rid, workspace / "浏览器 发布"], check=True)
    subprocess.run([sys.executable, "-B", REPO / "tests/Packaging/verify_conflicts.py", run, rid, version], check=True)


def verify_deployment(run, evidence, workspace, rid, version, key, package, expected, config, mode, single, standalone):
    print(f"Checking {rid} {mode}", flush=True)
    for pattern in ("Packaging/PortableConsumer/*.cs*", "Integration/PortableOffScreenSmoke/*.cs",
                    "Integration/SharedOffScreen/BrowserScenario.cs"):
        for source in (REPO / "tests").glob(pattern):
            dest = workspace / source.relative_to(REPO)
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, dest)
    project = workspace / "tests/Packaging/PortableConsumer/PortableConsumer.csproj"
    publish, cache = workspace / "浏览器 发布", workspace / "cache"
    props = [f"-p:CefSharpPInvokePackageVersion={version}", f"-p:RuntimeIdentifier={rid}",
             f"-p:PublishSingleFile={str(single).lower()}", f"-p:SelfContained={str(standalone).lower()}",
             f"-p:BaseIntermediateOutputPath={workspace}/obj/", f"-p:BaseOutputPath={workspace}/bin/"]
    subprocess.run(["dotnet", "restore", project, "--configfile", config, "--packages", cache, *props], check=True)
    shutil.copy2(workspace / "obj/project.assets.json", evidence / "project.assets.json")
    assets = read(evidence / "project.assets.json")
    target = assets["targets"][f"net8.0/{rid}"]
    tooling = {name for name in target if single and name.startswith("Microsoft.NET.ILLink.Tasks/")
               and not ({"runtime", "compile", "native"} & target[name].keys())}
    if set(target) != {key, *tooling} or set(assets["libraries"]) != set(target):
        raise ValueError(f"Unexpected consumer dependencies: {list(target)}")
    refs = {f"lib/net8.0/{name}" for name in (*CONTRACT, FACADE)}
    runtime = {f"runtimes/{rid}/lib/net8.0/{name}" for name in (*CONTRACT, FACADE, *BACKEND)}
    if set(target[key]["compile"]) != refs or set(target[key]["runtime"]) != runtime:
        raise ValueError(f"Incorrect selected assets for {key}: {target[key]}")
    package_root = cache / assets["libraries"][key]["path"]
    hashes = {}
    for name, source in expected.items():
        hashes[name] = sha256(source)
        if sha256(package_root / name) != hashes[name]:
            raise ValueError(f"Package asset differs from build: {name}")
    subprocess.run(["dotnet", "publish", project, "--no-restore", "-c", "Release", "-o", publish, *props], check=True)
    mac = rid == "osx-arm64"
    root = publish / f"{APP}.app" if mac else publish
    main = root / "Contents/MacOS" if mac else root
    app = main / APP
    deps_path = main / f"{APP}.deps.json"
    if single:
        inputs = [Path(line) for line in (workspace / "obj/bundle-inputs.txt").read_text(encoding="utf-8-sig").splitlines()]
        deps_path, = [file for file in inputs if file.name == f"{APP}.deps.json"]
        for file in runtime:
            source, = [path for path in inputs if path.name == Path(file).name]
            if sha256(source) != hashes[file] or (main / source.name).exists():
                raise ValueError(f"Incorrect embedded assembly: {file}")
    shutil.copy2(deps_path, evidence / "consumer.deps.json")
    deps = read(deps_path)
    graph = deps["targets"][deps["runtimeTarget"]["name"]]
    packs = [name for name in graph if name.startswith(f"runtimepack.Microsoft.NETCore.App.Runtime.{rid}/")]
    deployed = set(graph) - {name for name in tooling if not graph.get(name)}
    if (len(packs) != int(standalone) or set(graph[key]["runtime"]) != runtime or
            deployed != {key, f"{APP}/1.0.0", *packs}):
        raise ValueError(f"Unexpected dependencies in published app: {graph.keys()}")
    runtime_files = {Path(path).name for name in packs for kind in ("runtime", "native")
                     for path in graph[name].get(kind, {})}
    selected = {} if single else {(main / Path(file).name).resolve(): file for file in runtime}
    if not mac:
        prefix = f"tools/{rid}/"
        selected.update({root / name.removeprefix(prefix): name for name in hashes if name.startswith(prefix)})
        for name in ("Backend.Subprocess", "chrome-sandbox"):
            if not os.access(root / name, os.X_OK):
                raise ValueError(f"Missing execute permission: {name}")
    for file, origin in selected.items():
        if sha256(file) != hashes[origin]:
            raise ValueError(f"Published file differs from package: {file}")
    files = []
    for file in sorted(root.rglob("*")):
        if file.is_symlink():
            if not file.resolve(strict=True).is_relative_to(root):
                raise ValueError(f"Link escaped bundle: {file}")
            files.append(dict(path=str(file.relative_to(root)), target=os.readlink(file), mode=oct(file.lstat().st_mode & 0o7777)))
            continue
        if not file.is_file():
            continue
        if file.name.startswith(("CefSharp.BrowserSubprocess", "ijwhost", "TestRuntime", "CefSharp.Core.Runtime")):
            raise ValueError(f"Unexpected Windows asset: {file}")
        if file in selected:
            source = f"{key}/{selected[file]}"
        elif file.parent in (main, root / "Contents/Resources") and file.name in {APP + ext for ext in ("", ".dll", ".deps.json", ".pdb", ".runtimeconfig.json")}:
            source = project.name
        elif file.name in runtime_files:
            source = packs[0]
        elif mac:
            source = f"{key}/tools/{rid}/bundle.tar" if "Frameworks" in file.parts or "licenses" in file.parts else "bundle.py"
        else:
            raise ValueError(f"Unexpected publish asset: {file}")
        files.append(dict(path=str(file.relative_to(root)), source=source, sha256=sha256(file),
                          mode=oct(file.stat().st_mode & 0o7777)))
    modules = exercise(evidence, app, rid, single, standalone)
    versions = read(REPO / "eng/pinvoke/versions.lock.json")
    report = dict(status="passed", mode=mode, selfContained=standalone, singleFile=single, rid=rid, framework="net8.0", directPackage=key, packageSha256=sha256(package),
                  officialVersion=versions["officialVersion"], upstreamCommit=versions["upstreamCommit"],
                  cefVersion=versions["cef"]["version"], apiHash=versions["cef"]["distributions"][rid]["apiHash"],
                  restoreGraph=sorted(target), modules=modules, publishedFiles=files)
    report["packageBytes"] = package.stat().st_size
    if not mac:
        report["nativeOrigin"] = check_linux_library(run, main / "libcef.so")
    (evidence / "publish-manifest.json").write_text(json.dumps(report, indent=2) + "\n")
    print(f"Verified {key} in {evidence}", flush=True)
    return dict(mode=mode, manifest=str((evidence / "publish-manifest.json").relative_to(run)),
                process=read(evidence / "processes.json"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("rid", choices=("linux-x64", "osx-arm64"))
    parser.add_argument("--smoke", action="store_true")
    args = parser.parse_args()
    if host_rid() != args.rid:
        parser.error(f"{args.rid} requires a matching host")
    run = REPO / "artifacts/runtime" / args.rid / "packaging" / uuid.uuid4().hex
    verify(run, args.rid, pack(run, args.rid, "Release"), full=not args.smoke)
