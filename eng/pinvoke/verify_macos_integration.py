"""Build and exercise a real CEF app bundle on macOS arm64."""

import argparse
import ctypes
from functools import partial
import hashlib
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import platform
import plistlib
import re
import shutil
import signal
import struct
import subprocess
import sys
import threading
import time
import uuid

sys.dont_write_bytecode = True
from shared_offscreen import check_png, record_shared
from verify_linux_integration import REPO, PROJECT, generate, get_distribution, host_rid, official_contract, write_trx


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


def set_apphost_uuid(executable, identifier):
    # Single-file publishes start from the same SDK Mach-O. Give each bundle a distinct build UUID.
    with executable.open("r+b") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
        stream.seek(0)
        header = stream.read(32)
        magic, cpu_type = struct.unpack_from("<II", header)
        if (magic, cpu_type) != (0xFEEDFACF, 0x0100000C):
            raise ValueError(f"Expected a thin arm64 Mach-O: {executable}")
        count, commands_size = struct.unpack_from("<II", header, 16)
        commands = stream.read(commands_size)
        identity = uuid.uuid5(uuid.NAMESPACE_OID, f"{identifier}:{digest}")
        offset = 0
        for _ in range(count):
            command, length = struct.unpack_from("<II", commands, offset)
            if length < 8 or offset + length > len(commands):
                raise ValueError(f"Invalid Mach-O load command: {executable}")
            if command == 0x1B and length == 24:
                stream.seek(32 + offset + 8)
                stream.write(identity.bytes)
                return str(identity)
            offset += length
    raise ValueError(f"Missing Mach-O LC_UUID: {executable}")


def assemble_bundle(run, native, main_publish, helper_publish, name, portable):
    app = run / f"{name}.app"
    contents = app / "Contents"
    main = contents / "MacOS"
    contents.mkdir(parents=True)
    shutil.copytree(main_publish, main, symlinks=True)
    (contents / "Resources").mkdir()
    identifier = "org.cefsharp.pinvoke." + name.lower()
    write_plist(contents, name, identifier)
    identities = {identifier: set_apphost_uuid(main / name, identifier)} if portable else {}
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
        helper_id = identifier + ".helper" + plist_suffix
        write_plist(helper_contents, helper_name, helper_id, helper=True)
        if portable:
            identities[helper_id] = set_apphost_uuid(helper_executables / helper_name, helper_id)
        sign_bundle(helper)
        subprocess.run(["codesign", "--verify", "--strict", helper], check=True)
    probes = [] if portable else [REPO / "tests/Gui/MacAppKit/TrackingProbe.mm"]
    subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-dynamiclib", "-framework", "AppKit",
                    "-I", native, REPO / "src/Backend.Platform/MacAppKit.mm", *probes, "-o", main / "libBackend.AppKit.dylib"], check=True)
    sign_bundle(app)
    subprocess.run(["codesign", "--verify", "--strict", app], check=True)
    link = framework / "Versions" / "Current"
    if not link.is_symlink() or not (link / FRAMEWORK.removesuffix(".framework")).is_file():
        raise ValueError(f"Invalid framework version symlink in {app}.")
    if identities:
        (run / "bundle-identities.json").write_text(json.dumps(identities, indent=2) + "\n")
    return main / name


def publish(run, versions, cache, configuration, portable):
    native = get_distribution(RID, versions["cef"], cache)
    generated = run / "generated"
    generate(RID, versions["cef"], native, generated)
    main, helper = run / "host", run / "helper"
    contract = official_contract(run, versions)
    host_project = PROJECT.parent / "PortableOffScreenSmoke" if portable else PROJECT
    for project, output in ((host_project, main), (REPO / "src/Backend.Subprocess", helper)):
        subprocess.run(["dotnet", "publish", project, "-c", configuration, "-o", output,
                        "--artifacts-path", run / "build", f"-p:CefRid={RID}", f"-p:CefBindings={generated}",
                        f"-p:CefSharpRuntimeInputs={contract}", "--self-contained", "true", "-p:PublishSingleFile=true",
                        "-p:IncludeNativeLibrariesForSelfExtract=false", "-p:DebugType=embedded"], check=True)
    apps = run / ("可移植 发布" if portable else "浏览器 发布")
    apps.mkdir()
    return assemble_bundle(apps, native, main, helper, host_project.name, portable)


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


def build_driver(directory, stdout, stderr):
    driver = directory.parent / "DragDriver"
    subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-framework", "AppKit", "-framework", "CoreGraphics",
                    REPO / "tests/Gui/MacAppKit/DragDriver.mm", "-o", driver], check=True, stdout=stdout, stderr=stderr, timeout=45)


def drive_window(browser, directory, stdout, stderr):
    driver = directory.parent / "DragDriver"
    deadline = time.monotonic() + 45
    while not (directory / "window.json").is_file():
        if browser.poll() is not None or time.monotonic() >= deadline:
            raise RuntimeError("The AppKit probe did not publish an active window.")
        time.sleep(0.05)
    subprocess.run([driver, str(browser.pid)], cwd=directory, check=True, stdout=stdout, stderr=stderr, timeout=40)


def run_drag(run, app, url):
    # On a fresh desktop a visible key window can receive hover but no button events.
    # Only reopen before starting the gesture, and only after clean CEF shutdown.
    launches = []
    deadline = time.monotonic() + 90
    while True:
        result = run_case(run, app, url, "automated-drag")
        if result["outcome"] != "InputUnavailable":
            break
        if len(launches) == 7 or time.monotonic() >= deadline:
            result.update(outcome="Failed", error="AppKit content never received a click. No drag attempted.")
            break
        name = f"input-startup-{len(launches) + 1}"
        (run / "automated-drag").rename(run / name)
        result["name"] = name
        launches.append(result)
    result["inputStartup"] = launches
    return result


def run_case(run, app, url, mode, name=None, cycles=3):
    name = name or mode
    directory = run / name
    directory.mkdir()
    if mode == "popup":
        url = url.removesuffix("index.html") + "popup.html"
    report = dict(name=name, mode=mode, sandboxEnabled=mode != "unsandboxed", experimental=False,
                  forcedCleanup=False, children=[], switches=["--no-proxy-server"])
    started = time.monotonic()
    with (directory / "stdout.log").open("wb") as stdout, (directory / "stderr.log").open("wb") as stderr:
        if mode == "automated-drag" and not (run / "DragDriver").exists():
            try:
                build_driver(directory, stdout, stderr)
            except (OSError, subprocess.SubprocessError) as error:
                print((directory / "stderr.log").read_text(errors="replace")[-3500:], flush=True)
                report.update(outcome="Failed", error=str(error))
                return report
        fixture_args = [url, directory] if mode == "portable-app" else [mode, url, directory]
        args = [app, *report["switches"], "--", *fixture_args]
        env = dict(os.environ, CEF_PINVOKE_TEST_CYCLES=str(cycles))
        browser = subprocess.Popen(args, cwd=app.parent, env=env, stdout=stdout, stderr=stderr, start_new_session=True)
        report["browserPid"] = browser.pid
        try:
            if mode == "automated-drag":
                drive_window(browser, directory, stdout, stderr)
            if mode in ("sandboxed", "unsandboxed", "automated-drag", "scaled", "popup", "nested-loop", "tracking-loop", "desktop-drag", "custom-scheme", "portable-app", "script-lifecycle"):
                ready = directory / ("portable-ready.json" if mode == "portable-app" else "ready.json")
                while browser.poll() is None and not ready.is_file() and time.monotonic() - started < (120 if mode in ("desktop-drag", "automated-drag") else 45):
                    time.sleep(0.1)
                if not ready.is_file():
                    raise RuntimeError(f"{mode} did not complete its readiness checks (exit {browser.poll()}).")
                report["readiness"] = json.loads(ready.read_text())
                report["children"] = process_tree(browser.pid)
                if mode == "portable-app":
                    trace = (directory / "stderr.log").read_text(errors="replace")
                    renderer_pids = [int(pid) for pid in re.findall(r"CEF renderer (\d+) is ready", trace)]
                    if not renderer_pids or report["readiness"]["processId"] != browser.pid or executable(browser.pid) != str(app):
                        raise RuntimeError("The standalone app did not report its executable and renderer handshake.")
                    report["readiness"]["rendererPid"] = renderer_pids[-1]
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
            if mode in ("portable", "portable-app"):
                trace = (directory / "stderr.log").read_text(errors="replace")
                if "CEF Shutdown completed with 0 callback roots." not in trace:
                    raise RuntimeError("The portable host did not report a clean CEF Shutdown.")
                report["network"] = {name: json.loads((directory / f"{name}.json").read_text())
                                     for name in ("cookies", "requests", "resources")}
            elif "readiness" in report:
                report["shutdown"] = json.loads((directory / "closed.json").read_text())
            if "readiness" in report or mode == "portable":
                scale = 2 if mode in ("scaled", "popup") else 1
                report["screenshotBytes"] = check_png(directory / "screenshot.png", 320 * scale, 240 * scale,
                                                       [(160 * scale - 1, 120 * scale, b"\xdb\x34\x12"),
                                                        (160 * scale, 120 * scale, b"\x24\x68\xbc"),
                                                        (80 * scale, 120 * scale, b"\xdb\x34\x12"),
                                                        (240 * scale, 120 * scale, b"\x24\x68\xbc")])
            if mode in ("portable", "portable-app"):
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
            report["remainingHelpers"] = len(remaining)
            if mode in ("portable", "portable-app"):
                record_shared(directory, RID, "portable")
            report["outcome"] = "Passed"
            if mode == "automated-drag" and report["readiness"]["messagePump"].get("inputReady") is False:
                if (directory / "automation.json").exists() or not (directory / "undelivered.json").is_file():
                    raise RuntimeError("Unexpected drag while testing input readiness.")
                report["outcome"] = "InputUnavailable"
        except (RuntimeError, OSError, ValueError, subprocess.SubprocessError) as error:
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
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=REPO / "artifacts" / RID / "integration")
    parser.add_argument("--configuration", choices=("Release", "Debug"), default="Release")
    parser.add_argument("--build-only", action="store_true", help="Assemble the app bundles without running them")
    parser.add_argument("--stability", action="store_true", help="Run 20 cold starts and 100 create/close cycles")
    parser.add_argument("--gui", action="store_true", help="Run geometry and AppKit loop cases only")
    parser.add_argument("--automated-drag", action="store_true", help="Drag the AppKit title bar with system mouse events")
    parser.add_argument("--interactive", action="store_true", help="Require a real title-bar drag")
    parser.add_argument("--portable-app", action="store_true", help="Publish and verify the independent portable app")
    args = parser.parse_args()
    if (args.interactive and not args.gui) or (args.portable_app and args.gui):
        parser.error("--interactive requires --gui and --gui requires the lifecycle app")
    if args.automated_drag and (args.interactive or args.portable_app or args.build_only):
        parser.error("--automated-drag requires a noninteractive lifecycle run")
    if host_rid() != RID:
        parser.error(f"{RID} requires a macOS arm64 host")
    run = args.output.resolve() / uuid.uuid4().hex
    run.mkdir(parents=True)
    print(f"Integration results in {run}", flush=True)
    versions = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
    app = publish(run, versions, REPO / "artifacts/cef-cache", args.configuration, args.portable_app)
    if args.build_only:
        return 0
    sys.path.insert(0, str(PROJECT))
    from fixture_server import FixtureHandler

    with ThreadingHTTPServer(("127.0.0.1", 0), partial(FixtureHandler, directory=PROJECT / "fixture")) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            url = f"http://127.0.0.1:{server.server_port}/index.html"
            drag = run_drag(run, app, url) if args.automated_drag else None
            if args.gui:
                modes = ["sandboxed", "scaled", "popup", "nested-loop", "tracking-loop"]
                if args.interactive:
                    print("Drag the probe window by its title bar for at least two seconds.", flush=True)
                    modes.append("desktop-drag")
                reports = [run_case(run, app, url, mode) for mode in modes]
            elif args.portable_app:
                reports = [run_case(run, app, url, "portable-app")]
            else:
                reports = [run_case(run, app, url, mode) for mode in ("unsandboxed", "sandboxed", "scaled", "popup", "nested-loop", "tracking-loop",
                                                                     "custom-scheme", "script-lifecycle", "missing-helper", "protocol-mismatch")]
                reports.append(run_case(run, app, url, "portable"))
                reports.append(run_case(run, app, url, "repeated", cycles=100 if args.stability else 3))
                if args.stability and all(report["outcome"] == "Passed" for report in reports):
                    reports.extend(run_case(run, app, url, "sandboxed", name=f"cold-{number:02}") for number in range(1, 21))
            if drag:
                reports.append(drag)
        finally:
            server.shutdown()
            worker.join()
    info = dict(rid=RID, commit=subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip(),
                os=platform.platform(), app=str(app), portableApp=args.portable_app, upstreamCommit=versions["upstreamCommit"],
                cefVersion=versions["cef"]["version"], cefApiHash=versions["cef"]["distributions"][RID]["apiHash"], cases=reports)
    (run / "processes.json").write_text(json.dumps(info, indent=2) + "\n")
    if not args.portable_app:
        gui = {**info, "interactive": args.interactive, "desktopReview": "pending",
               "cases": [row for row in reports if row["name"] in
                         ("sandboxed", "scaled", "popup", "nested-loop", "tracking-loop", "desktop-drag", "automated-drag")]}
        (run / "gui.json").write_text(json.dumps(gui, indent=2) + "\n")
    if not write_trx(run / "integration.trx", reports, name="macOS CEF OffScreen"):
        return 1
    if args.automated_drag:
        sys.path.insert(0, str(REPO / "tests/Gui"))
        import automated_drag

        verification = automated_drag.verify(run / "gui.json", info["commit"])
        (run / "drag.verified.json").write_text(json.dumps(verification, indent=2) + "\n")
        print("Verified automated title-bar drag:", verification["messagePump"])
    return 0


if __name__ == "__main__":
    sys.exit(main())
