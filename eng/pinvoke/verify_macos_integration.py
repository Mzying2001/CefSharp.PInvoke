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
from verify_linux_integration import REPO, PROJECT, check_png, generate, get_distribution, host_rid, write_trx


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


def assemble_bundle(run, native, main_publish, helper_publish, name):
    app = run / f"{name}.app"
    contents = app / "Contents"
    main = contents / "MacOS"
    contents.mkdir(parents=True)
    shutil.copytree(main_publish, main, symlinks=True)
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
        subprocess.run(["codesign", "--force", "--sign", "-", helper], check=True)
    subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-dynamiclib", "-framework", "AppKit",
                    "-I", native, REPO / "src/Backend.Platform/MacAppKit.mm", "-o", main / "libBackend.AppKit.dylib"], check=True)
    subprocess.run(["codesign", "--force", "--sign", "-", app], check=True)
    return main / name


def publish(run, versions, cache):
    native = get_distribution(RID, versions["cef"], cache)
    generated = run / "generated"
    generate(RID, versions["cef"], native, generated)
    main, helper = run / "host", run / "helper"
    for project, output in ((PROJECT, main), (REPO / "src/Backend.Subprocess", helper)):
        subprocess.run(["dotnet", "publish", project, "-c", "Release", "-o", output,
                        "--artifacts-path", run / "build", f"-p:CefRid={RID}", f"-p:CefBindings={generated}"], check=True)
    apps = run / "浏览器 发布"
    apps.mkdir()
    return assemble_bundle(apps, native, main, helper, "BrowserLifecycle")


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


def run_case(run, app, url, mode):
    directory = run / mode
    directory.mkdir()
    report = dict(name=mode, experimental=False, forcedCleanup=False, children=[])
    started = time.monotonic()
    with (directory / "stdout.log").open("wb") as stdout, (directory / "stderr.log").open("wb") as stderr:
        browser = subprocess.Popen([app, "--", mode, url, directory], cwd=app.parent,
                                   stdout=stdout, stderr=stderr, start_new_session=True)
        report["browserPid"] = browser.pid
        try:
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
            (directory / "processes-inspected").touch()
            if browser.wait(timeout=35) != 0:
                raise RuntimeError(f"CEF app exited with code {browser.returncode}.")
            report["shutdown"] = json.loads((directory / "closed.json").read_text())
            report["screenshotBytes"] = check_png(directory / "screenshot.png", 320, 240,
                                                   [(80, 120, b"\xdb\x34\x12"), (240, 120, b"\x24\x68\xbc")])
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
    print(f"{mode}: {report['outcome']} ({report.get('error', 'exit 0')})", flush=True)
    if report["outcome"] == "Failed":
        for name in ("stderr.log", "cef.log"):
            path = directory / name
            if path.is_file():
                print(path.read_text(errors="replace")[-3500:], flush=True)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=REPO / "artifacts" / RID / "integration")
    args = parser.parse_args()
    if host_rid() != RID:
        parser.error(f"{RID} requires a macOS arm64 host")
    run = args.output.resolve() / uuid.uuid4().hex
    run.mkdir(parents=True)
    print(f"Integration results in {run}", flush=True)
    versions = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
    app = publish(run, versions, REPO / "artifacts/cef-cache")
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(SimpleHTTPRequestHandler, directory=PROJECT / "fixture")) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            url = f"http://127.0.0.1:{server.server_port}/index.html"
            reports = [run_case(run, app, url, mode) for mode in ("unsandboxed", "sandboxed")]
        finally:
            server.shutdown()
            worker.join()
    info = dict(rid=RID, os=platform.platform(), app=str(app), upstreamCommit=versions["upstreamCommit"],
                cefVersion=versions["cef"]["version"], cefApiHash=versions["cef"]["distributions"][RID]["apiHash"], cases=reports)
    (run / "processes.json").write_text(json.dumps(info, indent=2) + "\n")
    return 0 if write_trx(run / "integration.trx", reports) else 1


if __name__ == "__main__":
    sys.exit(main())
