"""Build and exercise a real CEF app bundle on macOS arm64."""

import argparse
import ctypes
import hashlib
from functools import partial
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import platform
import re
import signal
import subprocess
import sys
import threading
import time
import uuid

sys.dont_write_bytecode = True
from shared_offscreen import check_png, check_capture
from verify_linux_integration import REPO, PROJECT, generate, get_distribution, host_rid, official_contract, verify_performance, write_trx

sys.path.insert(0, str(REPO / "packaging/Native/osx-arm64"))
from bundle import assemble_bundle

RID = "osx-arm64"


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
    bridge = run / "libBackend.AppKit.dylib"
    probes = [] if portable else [REPO / "tests/Gui/MacAppKit/TrackingProbe.mm"]
    subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-dynamiclib", "-framework", "AppKit",
                    "-I", native, REPO / "src/Backend.Platform/MacAppKit.mm", *probes, "-o", bridge], check=True)
    app = assemble_bundle(apps, native, main, helper, host_project.name, portable, bridge)
    # Core probes for native assets relative to its own assembly location.
    core = app.parent / "CefSharp.Core.dll"
    expected = app.parents[1] / "Resources" / core.name
    if core.resolve() != expected.resolve() or core.read_bytes() != (contract / core.name).read_bytes():
        raise ValueError("The signed app must expose the locked Core assembly beside the apphost.")
    (run / "core-asset.json").write_text(json.dumps({
        "path": str(core.relative_to(app.parents[2])), "sha256": hashlib.sha256(core.read_bytes()).hexdigest()
    }) + "\n", encoding="utf-8")
    return app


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


def sample_slow_shutdown(process, directory, log):
    while process.poll() is None:
        if b"Entering cef_shutdown" in log.read_bytes():
            try:
                process.wait(timeout=2)
            except subprocess.TimeoutExpired:
                if b"Returned from cef_shutdown" not in log.read_bytes():
                    subprocess.run(["sample", str(process.pid), "1", "-file", directory / "shutdown-sample.log"],
                                   check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            return
        time.sleep(0.25)


def run_case(run, app, url, mode, name=None, cycles=3, working_directory=None, environment=None):
    name = name or mode
    directory = run / name
    directory.mkdir()
    if mode == "popup":
        url = url.removesuffix("index.html") + "popup.html"
    report = dict(name=name, mode=mode, sandboxEnabled=mode != "unsandboxed", experimental=False,
                  forcedCleanup=False, children=[], switches=["--no-proxy-server", "--use-mock-keychain"])
    started = time.monotonic()
    with (directory / "stdout.log").open("wb") as stdout, (directory / "stderr.log").open("wb") as stderr:
        if mode == "automated-drag":
            try:
                build_driver(directory, stdout, stderr)
            except (OSError, subprocess.SubprocessError) as error:
                print((directory / "stderr.log").read_text(errors="replace")[-3500:], flush=True)
                report.update(outcome="Failed", error=str(error))
                return report
        fixture_args = [url, directory] if mode == "portable-app" else [mode, url, directory]
        args = [app, *report["switches"], "--", *fixture_args]
        env = dict(os.environ, CEF_PINVOKE_TEST_CYCLES=str(cycles))
        browser = subprocess.Popen(args, cwd=working_directory or app.parent, env={**env, **(environment or {})},
                                   stdout=stdout, stderr=stderr, start_new_session=True)
        report["browserPid"] = browser.pid
        threading.Thread(target=sample_slow_shutdown, args=(browser, directory, directory / "stderr.log"),
                         daemon=True).start()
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
                    renderer_pids = [int(pid) for pid in re.findall(r"CEF renderer (\d+) (?:is ready|for browser)", trace)]
                    observed = executable(browser.pid)
                    report["executable"] = observed
                    actual = report["readiness"].get("executablePath")
                    if not renderer_pids or report["readiness"]["processId"] != browser.pid:
                        raise RuntimeError(f"Missing renderer handshake for process {browser.pid}: {report['readiness']}")
                    # proc_pidpath can return an alias for an app in the temporary directory.
                    if (not actual or not app.samefile(actual) or
                            (observed and Path(observed).exists() and not app.samefile(observed))):
                        raise RuntimeError(f"Expected {app}, observed process path {actual}, proc_pidpath {observed}")
                    report["readiness"]["rendererPid"] = renderer_pids[-1]
                renderer_pid = report["readiness"]["rendererPid"]
                renderer_name = f"{app.name} Helper (Renderer)"
                renderer = next((child for child in report["children"] if child["pid"] == renderer_pid), None)
                if not renderer or renderer["role"] != "renderer" or Path(renderer["executable"] or "").name != renderer_name:
                    raise RuntimeError(f"CEF handshake PID {renderer_pid} did not identify {renderer_name}.")
                if renderer["seatbeltClient"] != report["sandboxEnabled"]:
                    raise RuntimeError(f"CEF renderer PID {renderer_pid} has an unexpected Seatbelt launch argument.")
                (directory / "processes-inspected").touch()
            timeout = 720 if mode == "stress" else 180 if mode == "repeated" and cycles > 3 else 40
            if browser.wait(timeout=timeout) != 0:
                raise RuntimeError(f"CEF app exited with code {browser.returncode}.")
            if mode in ("portable", "portable-app"):
                trace = (directory / "stderr.log").read_text(errors="replace")
                if "CEF Shutdown completed with 0 callback roots." not in trace and "callback roots: 0." not in trace:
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
            if mode in ("repeated", "stress"):
                report["cycles"] = json.loads((directory / "cycles.json").read_text())
                if mode == "stress" and report["cycles"]["durationMs"] < 600000:
                    raise ValueError("Short stress run")
                if mode == "repeated" and len(report["cycles"]["samples"]) != cycles:
                    raise ValueError(f"Expected {cycles} create/close cycles")
            deadline = time.monotonic() + 5
            while remaining := process_tree(browser.pid):
                if time.monotonic() >= deadline:
                    raise RuntimeError(f"CEF left {len(remaining)} child processes behind.")
                time.sleep(0.1)
            report["remainingHelpers"] = len(remaining)
            if mode in ("portable", "portable-app"):
                check_capture(directory)
            report["outcome"] = "Passed"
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
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--stability", action="store_true", help="Run 20 cold starts and 100 create/close cycles")
    selection.add_argument("--exclude-gui", action="store_true", help="Run only non-GUI integration cases")
    selection.add_argument("--stability-only", action="store_true", help="Run only repeated and cold-start cases")
    selection.add_argument("--gui", action="store_true", help="Run geometry and AppKit loop cases only")
    parser.add_argument("--automated-drag", action="store_true", help="Drag the AppKit title bar with system mouse events")
    parser.add_argument("--interactive", action="store_true", help="Require a real title-bar drag")
    selection.add_argument("--portable-app", action="store_true", help="Publish and verify the independent portable app")
    parser.add_argument("--performance", action="store_true", help="Add ten minutes of browser stress to Stability")
    args = parser.parse_args()
    if args.performance and not args.stability_only:
        parser.error("--performance requires --stability-only")
    extended = args.stability or args.stability_only
    if args.interactive and not args.gui:
        parser.error("--interactive requires --gui and --gui requires the lifecycle app")
    if args.automated_drag and (args.interactive or args.portable_app or args.build_only or
                                args.exclude_gui or args.stability_only):
        parser.error("--automated-drag requires a noninteractive lifecycle run")
    if host_rid() != RID:
        parser.error(f"{RID} requires a macOS arm64 host")
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip()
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
            modes = []
            if args.portable_app:
                modes.append("portable-app")
            elif not args.stability_only:
                if not args.gui:
                    modes.append("unsandboxed")
                if not args.exclude_gui:
                    modes.extend(["sandboxed", "scaled", "popup", "nested-loop", "tracking-loop"])
                if args.interactive:
                    print("Drag the probe window by its title bar for at least two seconds.", flush=True)
                    modes.append("desktop-drag")
                if not args.gui:
                    modes.extend(["custom-scheme", "script-lifecycle", "missing-helper", "protocol-mismatch", "portable"])
            reports = [run_case(run, app, url, mode) for mode in modes]
            if not (args.gui or args.portable_app):
                reports.append(run_case(run, app, url, "repeated", cycles=100 if extended else 3))
                if extended and all(report["outcome"] == "Passed" for report in reports):
                    reports.extend(run_case(run, app, url, "sandboxed", name=f"cold-{number:02}") for number in range(1, 21))
                if args.performance:
                    reports.append(run_case(run, app, url, "stress"))
            if args.automated_drag:
                reports.append(run_case(run, app, url, "automated-drag"))
        finally:
            server.shutdown()
            worker.join()
    info = dict(rid=RID, commit=commit,
                os=platform.platform(), display="AppKit", app=str(app), portableApp=args.portable_app, upstreamCommit=versions["upstreamCommit"],
                cefVersion=versions["cef"]["version"], cefApiHash=versions["cef"]["distributions"][RID]["apiHash"], cases=reports)
    (run / "processes.json").write_text(json.dumps(info, indent=2) + "\n")
    if not (args.portable_app or args.exclude_gui or args.stability_only):
        gui = {**info, "interactive": args.interactive, "desktopReview": "pending",
               "cases": [row for row in reports if row["name"] in
                         ("sandboxed", "scaled", "popup", "nested-loop", "tracking-loop", "desktop-drag", "automated-drag")]}
        (run / "gui.json").write_text(json.dumps(gui, indent=2) + "\n")
    if not write_trx(run / "integration.trx", reports, name="macOS CEF OffScreen"):
        return 1
    if args.performance:
        verify_performance(run, RID, commit)
    if args.automated_drag:
        sys.path.insert(0, str(REPO / "tests/Gui"))
        import automated_drag

        verification = automated_drag.verify(run / "gui.json", info["commit"])
        (run / "drag.verified.json").write_text(json.dumps(verification, indent=2) + "\n")
        print("Verified automated title-bar drag:", verification["messagePump"])
    return 0


if __name__ == "__main__":
    sys.exit(main())
