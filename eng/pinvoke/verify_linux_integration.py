"""Publish and exercise the locked CEF distribution on Linux."""

import argparse
from contextlib import contextmanager
from functools import partial
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import platform
import re
import select
import shutil
import signal
import subprocess
import sys
import threading
import time
import urllib.request
import uuid
import xml.etree.ElementTree as ET
import zipfile


REPO = Path(__file__).resolve().parents[2]
PROJECT = REPO / "tests" / "Integration" / "BrowserLifecycle"
sys.path.insert(0, str(REPO / "tools" / "AbiProbe"))
sys.dont_write_bytecode = True
from shared_offscreen import check_png, check_capture
from verify import generate, get_distribution, host_rid, sha256

RID = host_rid()


def official_contract(run, versions):
    package = next(item for item in versions["packages"] if item["id"] == "CefSharp.Common.NETCore")
    assets = {name: f"runtimes/win-x64/lib/net6.0/{name}" for name in ("CefSharp.Core.dll", "CefSharp.dll")}
    for cached in (REPO / "artifacts/runtime/netcore/implementations", REPO / "artifacts/runtime/inputs"):
        if all((cached / name).is_file() and sha256(cached / name) == package["ridAssets"]["win-x64"][asset]
               for name, asset in assets.items()):
            return cached
    output = run / "official-contract"
    output.mkdir()
    archive = output / "CefSharp.Common.nupkg"
    with urllib.request.urlopen(package["url"], timeout=120) as response, archive.open("wb") as stream:
        shutil.copyfileobj(response, stream)
    if sha256(archive) != package["sha256"]:
        raise ValueError("The locked CefSharp.Common package digest differs")
    with zipfile.ZipFile(archive) as contents:
        for name, asset in assets.items():
            destination = output / name
            destination.write_bytes(contents.read(asset))
            if sha256(destination) != package["ridAssets"]["win-x64"][asset]:
                raise ValueError(f"The locked CefSharp contract asset differs: {asset}")
    return output


def publish(run, versions, cache):
    dist = get_distribution(RID, versions["cef"], cache)
    generated = run / "generated"
    generate(RID, versions["cef"], dist, generated)
    install = run / "浏览器 发布"
    for project in (REPO / "src" / "Backend.Subprocess", PROJECT):
        subprocess.run(["dotnet", "publish", project, "-c", "Release", "-o", install,
                        "--artifacts-path", run / "build", f"-p:CefRid={RID}", f"-p:CefBindings={generated}"], check=True)
    for source in (dist / "Release").iterdir():
        if ".so" in source.name or source.suffix in (".bin", ".json") or source.name == "chrome-sandbox":
            shutil.copy2(source, install / source.name, follow_symlinks=False)
    shutil.copytree(dist / "Resources", install, dirs_exist_ok=True, symlinks=True)
    return install


@contextmanager
def virtual_display(run):
    announce = ("import json, os, sys; "
                "print(json.dumps({key: os.environ[key] for key in ('DISPLAY', 'XAUTHORITY')}), flush=True); "
                "sys.stdin.read()")
    with (run / "xvfb.log").open("wb") as log:
        display = subprocess.Popen(["xvfb-run", "-a", "-s", "-screen 0 1280x720x24 -nolisten tcp",
                                    sys.executable, "-c", announce], stdin=subprocess.PIPE,
                                   stdout=subprocess.PIPE, stderr=log)
        try:
            if not select.select([display.stdout], [], [], 10)[0] or not (line := display.stdout.readline()):
                raise RuntimeError(f"Xvfb could not start. See {log.name}")
            yield json.loads(line)
        finally:
            display.stdin.close()
            display.wait(timeout=5)
            display.stdout.close()


def process_tree(root):
    processes = {}
    for directory in Path("/proc").iterdir():
        if not directory.name.isdecimal():
            continue
        pid = int(directory.name)
        try:
            stat = (directory / "stat").read_text(errors="replace").rsplit(")", 1)[1].split()
            processes[pid] = (stat[0], int(stat[1]), int(stat[2]), int(stat[19]))
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            continue
    parents = {root} | {pid for pid, stat in processes.items() if stat[2] == root}
    while True:
        children = {pid for pid, stat in processes.items() if stat[1] in parents} - parents
        if not children:
            break
        parents.update(children)
    report = []
    for pid in sorted(parents - {root}):
        state, ppid, _, started = processes[pid]
        directory = Path("/proc") / str(pid)
        sandbox = {}
        try:
            status = dict(line.split(":", 1) for line in (directory / "status").read_text().splitlines() if ":" in line)
            sandbox = dict(pids=[int(n) for n in status.get("NSpid", "").split()],
                           seccomp=int(status.get("Seccomp", 0)), noNewPrivs=int(status.get("NoNewPrivs", 0)))
            switches = (directory / "cmdline").read_bytes().split(b"\0")
            match = re.search(rb"(?:^|\s)--type=([\w-]+)", b" ".join(switches))
            role = match[1].decode() if match else ""
            executable = os.readlink(directory / "exe")
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            executable, role = None, ""
        report.append(dict(pid=pid, parentPid=ppid, startTicks=started, state=state, role=role, executable=executable, sandbox=sandbox))
    return report


def terminate_fixture_renderers(browser, install):
    # Chromium can start spares alongside the only open browser. Snapshot its
    # sandboxed helpers once so replacements started after the crash survive.
    def candidates():
        return {(row["pid"], row["startTicks"]) for row in process_tree(browser.pid)
                if row["role"] == "renderer" and row["executable"] == str(install / "Backend.Subprocess")
                and len(row["sandbox"]["pids"]) > 1 and row["sandbox"]["seccomp"] == 2
                and row["sandbox"]["noNewPrivs"] == 1}

    terminated = []
    for pid, started in sorted(candidates()):
        try:
            fd = os.pidfd_open(pid)
            try:
                if browser.poll() is None and (pid, started) in candidates():
                    signal.pidfd_send_signal(fd, signal.SIGKILL)
                    terminated.append(pid)
            finally:
                os.close(fd)
        except ProcessLookupError:
            # Spare renderers can disappear before the snapshot is processed.
            continue
    if not terminated:
        raise RuntimeError("No live sandboxed probe renderer")
    return terminated


def case(run, install, url, name, mode, display, switches, experimental=False, cycles=3, working_directory=None, environment=None, require_sandbox=False):
    directory = run / name
    directory.mkdir()
    env = os.environ.copy()
    for key in ("DISPLAY", "WAYLAND_DISPLAY", "WAYLAND_SOCKET", "XAUTHORITY"):
        env.pop(key, None)
    if display:
        env.update(display)
    if require_sandbox:
        env["CEF_PINVOKE_TEST_SANDBOX"] = "1"
    if mode == "repeated":
        env["CEF_PINVOKE_TEST_CYCLES"] = str(cycles)
    if mode == "popup":
        url = url.removesuffix("index.html") + "popup.html"
    args = ([install / "OffScreenConsumer", url, directory] if mode == "offscreen" else
            [install / "BrowserLifecycle", *switches, "--", mode, url, directory])
    report = dict(name=name, experimental=experimental, display=env.get("DISPLAY"), switches=switches,
                  forcedCleanup=False, children=[])
    start = time.monotonic()
    observed = {}
    with (directory / "stdout.log").open("wb") as stdout, (directory / "stderr.log").open("wb") as stderr:
        browser = subprocess.Popen(args, cwd=working_directory or install, env={**env, **(environment or {})},
                                   stdout=stdout, stderr=stderr, start_new_session=True)
        report["browserPid"] = browser.pid
        try:
            ready = directory / "ready.json"
            expects_browser = mode in ("dedicated-helper", "same-entry", "scaled", "sandboxed", "popup", "custom-scheme", "script-lifecycle")
            wait_limit = 180 if mode == "repeated" else 120 if mode == "offscreen" else 45
            while mode != "stress" and browser.poll() is None and not ready.is_file() and time.monotonic() - start < wait_limit:
                if (mode == "offscreen" and require_sandbox and "terminatedProbePids" not in report and
                        (directory / "renderer-ready").is_file()):
                    report["terminatedProbePids"] = terminate_fixture_renderers(browser, install)
                if experimental:
                    observed.update((row["pid"], row) for row in process_tree(browser.pid) if row["executable"])
                time.sleep(0.1)
            if expects_browser or mode == "offscreen":
                if not ready.is_file():
                    raise RuntimeError(f"Missing renderer readiness for {mode} (exit {browser.poll()})")
                report["readiness"] = json.loads(ready.read_text())
                observed.update((row["pid"], row) for row in process_tree(browser.pid))
                if mode == "offscreen":
                    trace = (directory / "stderr.log").read_text(errors="replace")
                    pids = re.findall(r"CEF renderer (\d+) for browser", trace)
                    if not pids or report["readiness"]["processId"] != browser.pid:
                        raise RuntimeError("Missing OffScreen renderer handshake")
                    report["readiness"]["rendererPid"] = int(pids[-1])
                renderer = observed.get(report["readiness"]["rendererPid"])
                exe = install / ("BrowserLifecycle" if mode == "same-entry" else "Backend.Subprocess")
                if require_sandbox:
                    matches = [row for row in observed.values() if row["role"] == "renderer" and
                               row["executable"] == str(exe) and len(row["sandbox"]["pids"]) > 1 and
                               row["sandbox"]["pids"][-1] == report["readiness"]["rendererPid"]]
                    if not matches or any(row["sandbox"]["seccomp"] != 2 or
                                          row["sandbox"]["noNewPrivs"] != 1 for row in matches):
                        raise RuntimeError("Missing sandboxed renderer with the reported namespace PID")
                    report["sandboxRendererPids"] = sorted(row["pid"] for row in matches)
                    renderer = matches[0]
                if not renderer or renderer["role"] != "renderer" or renderer["executable"] != str(exe):
                    raise RuntimeError(f"Handshake PID did not identify a renderer running {exe}")
                (directory / "processes-inspected").touch()
            if browser.wait(timeout=720 if mode == "stress" else 35) != 0:
                raise RuntimeError(f"Browser exited with status {browser.returncode}. See stderr.log and cef.log")
            if expects_browser:
                report["shutdown"] = json.loads((directory / "closed.json").read_text())
            if expects_browser or mode == "offscreen":
                scale = 2 if mode in ("scaled", "popup") else 1
                report["screenshotBytes"] = check_png(directory / "screenshot.png", 320 * scale, 240 * scale,
                                                      [(160 * scale - 1, 120 * scale, b"\xdb\x34\x12"),
                                                        (160 * scale, 120 * scale, b"\x24\x68\xbc"),
                                                        (80 * scale, 120 * scale, b"\xdb\x34\x12"),
                                                       (240 * scale, 120 * scale, b"\x24\x68\xbc")])
            if mode == "offscreen":
                report["clipBytes"] = check_png(directory / "clip.png", 64, 40, [(32, 20, b"\xdb\x34\x12")])
                trace = (directory / "stderr.log").read_text(errors="replace")
                if "callback roots: 0." not in trace:
                    raise RuntimeError("The OffScreen host did not report a clean CEF Shutdown.")
                report["network"] = {name: json.loads((directory / f"{name}.json").read_text())
                                     for name in ("cookies", "requests", "resources")}
            if mode in ("repeated", "stress"):
                report["cycles"] = json.loads((directory / "cycles.json").read_text())
                if mode == "stress" and report["cycles"]["durationMs"] < 600000:
                    raise ValueError("Short stress run")
                if mode == "repeated" and len(report["cycles"]["samples"]) != cycles:
                    raise ValueError(f"Expected {cycles} create/close cycles")
            end = time.monotonic() + 5
            while remaining := process_tree(browser.pid):
                if time.monotonic() >= end:
                    raise RuntimeError(f"CEF left {len(remaining)} child processes after shutdown")
                time.sleep(0.05)
            report["remainingHelpers"] = len(remaining)
            if mode == "offscreen":
                check_capture(directory)
            report["outcome"] = "Passed"
        except (RuntimeError, OSError, ValueError, subprocess.TimeoutExpired) as error:
            report["outcome"] = "Failed"
            report["error"] = str(error)
            remaining = process_tree(browser.pid)
            (directory / "failure-tree.json").write_text(json.dumps(remaining, indent=2))
            if browser.poll() is None or any(row["state"] != "Z" for row in remaining):
                report["forcedCleanup"] = True
                try:
                    os.killpg(browser.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                browser.wait(timeout=5)
        report["browserExitCode"] = browser.returncode
    report["children"] = list(observed.values())
    report["durationSeconds"] = round(time.monotonic() - start, 3)
    print(f"{name}: {report['outcome']} ({report.get('error', 'exit 0')})", flush=True)
    return report


def write_trx(path, reports, name="Linux CEF OffScreen"):
    tests = [report for report in reports if not report["experimental"]]
    root = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010",
                      id=str(uuid.uuid4()), name=name)
    results = ET.SubElement(root, "Results")
    definitions = ET.SubElement(root, "TestDefinitions")
    for report in tests:
        identifier, execution = str(uuid.uuid4()), str(uuid.uuid4())
        result = ET.SubElement(results, "UnitTestResult", testId=identifier, executionId=execution,
                               testName=report["name"], outcome=report["outcome"],
                               testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b")
        unit = ET.SubElement(definitions, "UnitTest", id=identifier, name=report["name"])
        ET.SubElement(unit, "Execution", id=execution)
        ET.SubElement(unit, "TestMethod", className="BrowserLifecycle", name=report["name"])
        if "error" in report:
            ET.SubElement(ET.SubElement(ET.SubElement(result, "Output"), "ErrorInfo"), "Message").text = report["error"]
    failed = sum(report["outcome"] == "Failed" for report in tests)
    summary = ET.SubElement(root, "ResultSummary", outcome="Failed" if failed else "Completed")
    ET.SubElement(summary, "Counters", total=str(len(tests)), executed=str(len(tests)),
                  passed=str(len(tests) - failed), failed=str(failed))
    ET.indent(root)
    ET.ElementTree(root).write(path, encoding="utf-8", xml_declaration=True)
    return failed == 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=REPO / "artifacts" / RID / "integration")
    selection = parser.add_mutually_exclusive_group()
    selection.add_argument("--exclude-gui", action="store_true", help="Run only non-GUI integration cases")
    selection.add_argument("--stability-only", action="store_true", help="Run only repeated and cold-start cases")
    selection.add_argument("--gui", action="store_true", help="Run the Xvfb geometry and popup cases only")
    parser.add_argument("--experiments", action="store_true", help="Record zygote and display failure experiments")
    selection.add_argument("--stability", action="store_true", help="Run 20 cold starts and 100 create/close cycles")
    parser.add_argument("--performance", action="store_true", help="Add ten minutes of browser stress to Stability")
    args = parser.parse_args()
    if args.performance and not args.stability_only:
        parser.error("--performance requires --stability-only")
    extended = args.stability or args.stability_only
    if args.experiments and (args.gui or args.stability_only):
        parser.error("--experiments requires integration cases")
    if not RID or not RID.startswith("linux-"):
        parser.error(f"{RID} requires a native Linux execution environment")
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip()
    run = args.output.resolve() / uuid.uuid4().hex
    run.mkdir(parents=True)
    print(f"Integration results in {run}", flush=True)
    versions = json.loads((REPO / "eng" / "pinvoke" / "versions.lock.json").read_text(encoding="utf-8-sig"))
    install = publish(run, versions, REPO / "artifacts" / "cef-cache")
    if args.stability_only:
        from native_payload import linux_renderer
        dist = get_distribution(RID, versions["cef"], REPO / "artifacts/cef-cache")
        linux_renderer(dist, install / "Backend.Subprocess", run / "generated")
    sys.path.insert(0, str(PROJECT))
    from fixture_server import FixtureHandler

    with ThreadingHTTPServer(("127.0.0.1", 0), partial(FixtureHandler, directory=PROJECT / "fixture")) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        url = f"http://127.0.0.1:{server.server_port}/index.html"
        run_case = partial(case, run, install, url, require_sandbox=args.stability_only)
        try:
            with virtual_display(run) as display:
                x11 = ["--no-zygote", "--ozone-platform=x11"]
                if args.stability_only:
                    x11.remove("--no-zygote")
                reports = []
                if not (args.exclude_gui or args.stability_only):
                    reports.extend([run_case("dedicated-helper", "dedicated-helper", display, x11),
                                    run_case("scale-two", "scaled", display, x11),
                                    run_case("popup", "popup", display, x11)])
                if not (args.gui or args.stability_only):
                    reports.extend(run_case(mode, mode, display, x11) for mode in ("same-entry", "script-lifecycle", "custom-scheme"))
                    reports.append(run_case("headless", "dedicated-helper", None, ["--no-zygote", "--ozone-platform=headless"]))
                    reports.extend(run_case(mode, mode, None, x11) for mode in ("missing-helper", "protocol-mismatch"))
                    reports.append(run_case("utf8-argv", "utf8-argv", None, ["--probe=中文 空格", ""]))
                if args.stability_only and not args.performance:
                    reports.append(run_case("custom-scheme", "custom-scheme", display, x11))
                    reports.append(run_case("headless", "dedicated-helper", None, ["--ozone-platform=headless"]))
                if not args.gui:
                    reports.append(run_case("repeated", "repeated", display, x11, cycles=100 if extended else 3))
                    if extended:
                        reports.extend(run_case(f"cold-{number:02}", "dedicated-helper", display, x11) for number in range(1, 21))
                    if args.performance:
                        reports.append(run_case("stress", "stress", display, x11))
                    if args.experiments:
                        reports.append(run_case("zygote", "same-entry", display, ["--ozone-platform=x11"], experimental=True))
                        reports.append(run_case("namespace-sandbox", "sandboxed", display,
                                                ["--disable-setuid-sandbox", "--ozone-platform=x11"], experimental=True))
                        reports.append(run_case("x11-without-display", "dedicated-helper", None, x11, experimental=True))
        finally:
            server.shutdown()
            worker.join()
    report = dict(rid=RID, commit=commit,
                  os=platform.platform(), display="Xvfb/X11", distribution=platform.freedesktop_os_release(),
                  upstreamCommit=versions["upstreamCommit"], cefVersion=versions["cef"]["version"],
                  cefApiHash=versions["cef"]["distributions"][RID]["apiHash"], cases=reports)
    (run / "processes.json").write_text(json.dumps(report, indent=2) + "\n")
    if not (args.exclude_gui or args.stability_only):
        gui = {**report, "display": "Xvfb/X11", "desktopReview": "pending",
               "cases": [row for row in reports if row["name"] in ("dedicated-helper", "scale-two", "popup")]}
        (run / "gui.json").write_text(json.dumps(gui, indent=2) + "\n")
    if not write_trx(run / "integration.trx", reports):
        return 1
    if args.performance:
        verify_performance(run, RID, commit)
    return 0


def verify_performance(run, rid, commit):
    subprocess.run([sys.executable, "-B", REPO / "tests/Switch/performance.py", run, rid, commit], check=True)


if __name__ == "__main__":
    sys.exit(main())
