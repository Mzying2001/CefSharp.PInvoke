"""Build and exercise a real CEF app bundle on macOS arm64."""

import argparse
import ctypes
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import platform
import plistlib
import re
import shutil
import signal
import subprocess
import sys
import threading
import time
import uuid

sys.dont_write_bytecode = True
from verify_linux_integration import REPO, PROJECT, check_png, generate, get_distribution, host_rid, official_contract, write_trx


RID = "osx-arm64"
FRAMEWORK = "Chromium Embedded Framework.framework"
HELPER_ROLES = {"": "", " (Alerts)": ".alerts", " (GPU)": ".gpu", " (Plugin)": ".plugin", " (Renderer)": ".renderer"}


def write_plist(contents, name, identifier, helper=False):
    values = dict(CFBundleExecutable=name, CFBundleName=name, CFBundleDisplayName=name,
                  CFBundleIdentifier=identifier, CFBundlePackageType="APPL", CFBundleVersion="1",
                  CFBundleShortVersionString="1.0", NSHighResolutionCapable=True)
    if helper:
        values["LSBackgroundOnly"] = True
    else:
        values["NSPrincipalClass"] = "CefSharpApplication"
    with (contents / "Info.plist").open("wb") as stream:
        plistlib.dump(values, stream)


def sign_bundle(bundle):
    for library in (bundle / "Contents" / "MacOS").glob("*.dylib"):
        subprocess.run(["codesign", "--force", "--sign", "-", library], check=True)
    subprocess.run(["codesign", "--force", "--sign", "-", bundle], check=True)


def assemble_bundle(run, native, main_publish, helper_publish, executable_name, name=None):
    name = name or executable_name
    app = run / f"{name}.app"
    contents = app / "Contents"
    main = contents / "MacOS"
    contents.mkdir(parents=True)
    shutil.copytree(main_publish, main, symlinks=True)
    if name != executable_name:
        (main / executable_name).rename(main / name)
    (contents / "Resources").mkdir()
    identifier = "org.cefsharp.pinvoke." + name.lower()
    write_plist(contents, name, identifier)
    framework_root = contents / "Frameworks"
    framework_root.mkdir()
    source = native / "Release" / FRAMEWORK
    framework = framework_root / FRAMEWORK
    if (source / "Versions").exists():
        shutil.copytree(source, framework, symlinks=True)
    else:
        version = framework / "Versions" / "A"
        shutil.copytree(source, version, symlinks=True)
        (framework / "Versions" / "Current").symlink_to("A")
        for child in version.iterdir():
            (framework / child.name).symlink_to(Path("Versions/Current") / child.name)

    for suffix, plist_suffix in HELPER_ROLES.items():
        helper_name = f"{name} Helper{suffix}"
        helper = framework_root / f"{helper_name}.app"
        helper_contents = helper / "Contents"
        helper_executables = helper_contents / "MacOS"
        helper_contents.mkdir(parents=True)
        shutil.copytree(helper_publish, helper_executables, symlinks=True)
        (helper_executables / "Backend.Subprocess").rename(helper_executables / helper_name)
        write_plist(helper_contents, helper_name, identifier + ".helper" + plist_suffix, helper=True)
        sign_bundle(helper)
    subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-dynamiclib", "-framework", "AppKit",
                    "-I", native, REPO / "src/Backend.Platform/MacAppKit.mm", "-o", main / "libBackend.AppKit.dylib"], check=True)
    sign_bundle(app)
    return main / name


def publish(run, versions, cache, configuration):
    native = get_distribution(RID, versions["cef"], cache)
    generated = run / "generated"
    generate(RID, versions["cef"], native, generated)
    main, helper, portable = run / "host", run / "helper", run / "portable-host"
    contract = official_contract(run, versions)
    for project, output in ((PROJECT, main), (REPO / "src/Backend.Subprocess", helper),
                            (PROJECT.parent / "PortableOffScreenSmoke", portable)):
        subprocess.run(["dotnet", "publish", project, "-c", configuration, "-o", output,
                        "--artifacts-path", run / "build", f"-p:CefRid={RID}", f"-p:CefBindings={generated}",
                        f"-p:CefSharpRuntimeInputs={contract}", "--self-contained", "true", "-p:PublishSingleFile=true",
                        "-p:IncludeNativeLibrariesForSelfExtract=false", "-p:DebugType=embedded"], check=True)
    apps = run / "浏览器 发布"
    apps.mkdir()
    app = assemble_bundle(apps, native, main, helper, "BrowserLifecycle")
    portable_apps = run / "可移植 发布"
    portable_apps.mkdir()
    portable_app = assemble_bundle(portable_apps, native, portable, helper, "BrowserLifecycle")
    return app, portable_app, (native, main, helper)


def executable(pid):
    library = ctypes.CDLL("/usr/lib/libproc.dylib")
    path = ctypes.create_string_buffer(4096)
    return os.fsdecode(path.value) if library.proc_pidpath(pid, path, len(path)) > 0 else None


def process_tree(root):
    snapshot = {}
    table = subprocess.check_output(["ps", "-ww", "-axo", "pid=,ppid=,pgid=,state=,command="], text=True)
    for line in table.splitlines():
        fields = line.split(maxsplit=4)
        if len(fields) != 5 or not fields[0].isdecimal():
            continue
        pid, ppid, pgid = map(int, fields[:3])
        snapshot[pid] = (ppid, pgid, fields[3], fields[4])
    parents = {root} | {pid for pid, fields in snapshot.items() if fields[1] == root}
    while True:
        children = {pid for pid, fields in snapshot.items() if fields[0] in parents} - parents
        if not children:
            break
        parents.update(children)
    report = []
    for pid in sorted(parents - {root}):
        ppid, _, state, command = snapshot[pid]
        role = re.search(r"(?:\s|^)--type=([^\s]+)", command)
        report.append(dict(pid=pid, parentPid=ppid, state=state, role=role[1] if role else "",
                           executable=executable(pid), seatbeltClient="--seatbelt-client=" in command))
    return report


def run_case(run, app, url, mode, name=None, cycles=3):
    name = name or mode
    directory = run / name
    directory.mkdir()
    if mode == "popup":
        url = url.removesuffix("index.html") + "popup.html"
    report = dict(name=name, mode=mode, sandboxEnabled=mode != "unsandboxed", experimental=False,
                  forcedCleanup=False, children=[])
    started = time.monotonic()
    with (directory / "stdout.log").open("wb") as stdout, (directory / "stderr.log").open("wb") as stderr:
        args = [app, "--", mode, url, directory]
        if mode == "portable":
            args.insert(1, f"--log-net-log={directory / 'network.json'}")
        env = dict(os.environ, CEF_PINVOKE_TEST_CYCLES=str(cycles))
        browser = subprocess.Popen(args, cwd=app.parent, env=env, stdout=stdout, stderr=stderr, start_new_session=True)
        report["browserPid"] = browser.pid
        try:
            if mode == "portable":
                observed = {}
                for _ in range(25):
                    if browser.poll() is not None:
                        break
                    observed.update((child["pid"], child) for child in process_tree(browser.pid) if child["role"])
                    time.sleep(0.2)
                report["children"] = list(observed.values())
                print(f"{name} children: {json.dumps(report['children'])}", flush=True)
            if mode in ("sandboxed", "unsandboxed", "scaled", "popup", "nested-loop"):
                ready = directory / "ready.json"
                while browser.poll() is None and not ready.is_file() and time.monotonic() - started < 45:
                    time.sleep(0.1)
                if not ready.is_file():
                    raise RuntimeError(f"CEF app did not produce a renderer handshake and first frame (exit {browser.poll()}).")
                report["readiness"] = json.loads(ready.read_text())
                report["children"] = process_tree(browser.pid)
                renderer_pid = report["readiness"]["rendererPid"]
                renderer_name = f"{app.name} Helper (Renderer)"
                renderer = next((child for child in report["children"] if child["pid"] == renderer_pid), None)
                if not renderer or renderer["role"] != "renderer" or Path(renderer["executable"] or "").name != renderer_name:
                    raise RuntimeError(f"CEF handshake PID {renderer_pid} did not identify {renderer_name}.")
                if renderer["seatbeltClient"] != report["sandboxEnabled"]:
                    raise RuntimeError(f"CEF renderer PID {renderer_pid} has an unexpected Seatbelt launch argument.")
                (directory / "processes-inspected").touch()
            if browser.wait(timeout=180 if mode == "repeated" and cycles > 3 else 40) != 0:
                raise RuntimeError(f"CEF app exited with code {browser.returncode}.")
            if "readiness" in report:
                report["shutdown"] = json.loads((directory / "closed.json").read_text())
            if "readiness" in report or mode == "portable":
                scale = 2 if mode in ("scaled", "popup") else 1
                report["screenshotBytes"] = check_png(directory / "screenshot.png", 320 * scale, 240 * scale,
                                                       [(80 * scale, 120 * scale, b"\xdb\x34\x12"),
                                                        (240 * scale, 120 * scale, b"\x24\x68\xbc")])
            if mode == "portable":
                report["clipBytes"] = check_png(directory / "clip.png", 64, 40, [(32, 20, b"\xdb\x34\x12")])
            if mode == "repeated":
                report["cycles"] = json.loads((directory / "cycles.json").read_text())
                if len(report["cycles"]["samples"]) != cycles:
                    raise ValueError(f"Expected {cycles} create/close cycles")
            deadline = time.monotonic() + 5
            while remaining := process_tree(browser.pid):
                if time.monotonic() >= deadline:
                    raise RuntimeError(f"CEF left {len(remaining)} child processes behind.")
                time.sleep(0.1)
            report["outcome"] = "Passed"
        except (RuntimeError, OSError, ValueError, subprocess.TimeoutExpired) as error:
            report.update(outcome="Failed", error=str(error))
            remaining = process_tree(browser.pid)
            (directory / "failure-tree.json").write_text(json.dumps(remaining, indent=2))
            if remaining or browser.poll() is None:
                report["forcedCleanup"] = True
                try:
                    os.killpg(browser.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                browser.wait(timeout=5)
        report["browserExitCode"] = browser.returncode
    print(f"{name}: {report['outcome']} ({report.get('error', 'exit 0')})", flush=True)
    if report["outcome"] == "Failed":
        for name in ("stdout.log", "stderr.log", "cef.log"):
            path = directory / name
            if path.is_file():
                print(path.read_text(errors="replace")[-3500:], flush=True)
        network = directory / "network.json"
        if network.is_file():
            try:
                log = json.loads(network.read_text())
                types = {value: name for name, value in log["constants"]["logEventTypes"].items()}
                probe_host = url.split("/")[2]
                sources = {event["source"]["id"] for event in log["events"] if probe_host in str(event.get("params", {}))}
                print(f"{name} fixture network events: {[types.get(event['type']) for event in log['events'] if event['source']['id'] in sources][:40]}", flush=True)
            except (ValueError, KeyError):
                print(f"{name} network log was incomplete.", flush=True)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=REPO / "artifacts" / RID / "integration")
    parser.add_argument("--configuration", choices=("Release", "Debug"), default="Release")
    parser.add_argument("--build-only", action="store_true", help="Assemble the app bundles without running them")
    parser.add_argument("--stability", action="store_true", help="Run 20 cold starts and 100 create/close cycles")
    args = parser.parse_args()
    if host_rid() != RID:
        parser.error(f"{RID} requires a macOS arm64 host")
    run = args.output.resolve() / uuid.uuid4().hex
    run.mkdir(parents=True)
    print(f"Integration results in {run}", flush=True)
    versions = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
    app, portable, inputs = publish(run, versions, REPO / "artifacts/cef-cache", args.configuration)
    if args.build_only:
        return 0
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(SimpleHTTPRequestHandler, directory=PROJECT / "fixture")) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            url = f"http://127.0.0.1:{server.server_port}/index.html"
            reports = [run_case(run, app, url, mode) for mode in ("unsandboxed", "sandboxed", "scaled", "popup", "nested-loop",
                                                                 "missing-helper", "protocol-mismatch")]
            portable_report = run_case(run, portable, url, "portable")
            reports.append(portable_report)
            if portable_report["outcome"] == "Failed":
                control_root = run / "portable-control-bundle"
                control_root.mkdir()
                control = assemble_bundle(control_root, *inputs, "BrowserLifecycle", name="OffScreen")
                comparison = run_case(run, control, url, "sandboxed", name="portable-bundle-control")
                comparison["experimental"] = True
                reports.append(comparison)
            reports.append(run_case(run, app, url, "repeated", cycles=100 if args.stability else 3))
            if args.stability:
                reports.extend(run_case(run, app, url, "sandboxed", name=f"cold-{number:02}") for number in range(1, 21))
        finally:
            server.shutdown()
            worker.join()
    info = dict(rid=RID, os=platform.platform(), app=str(app), upstreamCommit=versions["upstreamCommit"],
                cefVersion=versions["cef"]["version"], cefApiHash=versions["cef"]["distributions"][RID]["apiHash"], cases=reports)
    (run / "processes.json").write_text(json.dumps(info, indent=2) + "\n")
    return 0 if write_trx(run / "integration.trx", reports, name="macOS CEF OffScreen") else 1


if __name__ == "__main__":
    sys.exit(main())
