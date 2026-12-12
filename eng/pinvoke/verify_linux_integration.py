"""Publish and exercise the locked CEF distribution on Linux x64."""

import argparse
from contextlib import contextmanager
from functools import partial
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import platform
import select
import shutil
import signal
import struct
import subprocess
import sys
import threading
import time
import urllib.request
import uuid
import xml.etree.ElementTree as ET
import zipfile
import zlib


REPO = Path(__file__).resolve().parents[2]
RID = "linux-x64"
PROJECT = REPO / "tests" / "Integration" / "BrowserLifecycle"
sys.path.insert(0, str(REPO / "tools" / "AbiProbe"))
sys.dont_write_bytecode = True
from verify import generate, get_distribution, host_rid, sha256


def official_contract(run, versions):
    package = next(item for item in versions["packages"] if item["id"] == "CefSharp.Common")
    assets = {name: f"lib/net462/{name}" for name in ("CefSharp.Core.dll", "CefSharp.dll")}
    cached = REPO / "artifacts" / "runtime" / "inputs"
    if all((cached / name).is_file() and sha256(cached / name) == package["winX64Assets"][asset]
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
            if sha256(destination) != package["winX64Assets"][asset]:
                raise ValueError(f"The locked CefSharp contract asset differs: {asset}")
    return output


def publish(run, versions, cache):
    dist = get_distribution(RID, versions["cef"], cache)
    generated = run / "generated"
    generate(RID, versions["cef"], dist, generated)
    install = run / "浏览器 发布"
    contract = official_contract(run, versions)
    for project in (REPO / "src" / "Backend.Subprocess", PROJECT, PROJECT.parent / "PortableOffScreenSmoke"):
        subprocess.run(["dotnet", "publish", project, "-c", "Release", "-o", install,
                        "--artifacts-path", run / "build", f"-p:CefRid={RID}", f"-p:CefBindings={generated}",
                        f"-p:CefSharpRuntimeInputs={contract}"], check=True)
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
        try:
            switches = (directory / "cmdline").read_bytes().split(b"\0")
            role = next((item[7:].decode(errors="replace") for item in switches if item.startswith(b"--type=")), "")
            executable = os.readlink(directory / "exe")
        except (FileNotFoundError, ProcessLookupError, PermissionError):
            executable, role = None, ""
        report.append(dict(pid=pid, parentPid=ppid, startTicks=started, state=state, role=role, executable=executable))
    return report


def check_png(path, width, height, points):
    image = path.read_bytes()
    if image[:8] != b"\x89PNG\r\n\x1a\n" or image[12:16] != b"IHDR":
        raise ValueError("DevTools did not return a PNG")
    actual_width, actual_height, depth, color_type, compression, filter_method, interlace = struct.unpack_from(">IIBBBBB", image, 16)
    if ((actual_width, actual_height, depth, compression, filter_method, interlace) != (width, height, 8, 0, 0, 0)
            or color_type not in (2, 6)):
        raise ValueError("Unexpected DevTools PNG layout")
    chunks = []
    position = 8
    while position < len(image):
        length, kind = struct.unpack_from(">I4s", image, position)
        if kind == b"IDAT":
            chunks.append(image[position + 8:position + 8 + length])
        position += length + 12
    pixels = zlib.decompress(b"".join(chunks))
    channels = 3 if color_type == 2 else 4
    stride = width * channels
    previous = bytearray(stride)
    points_by_row = {}
    for x, y, rgb in points:
        points_by_row.setdefault(y, []).append((x, rgb))
    for y in range(height):
        offset = y * (stride + 1)
        filter_type, row = pixels[offset], bytearray(pixels[offset + 1:offset + 1 + stride])
        for x in range(stride):
            left = row[x - channels] if x >= channels else 0
            up = previous[x]
            upper_left = previous[x - channels] if x >= channels else 0
            if filter_type == 4:
                center = left + up - upper_left
                distances = (abs(center - left), abs(center - up), abs(center - upper_left))
                predictor = (left, up, upper_left)[distances.index(min(distances))]
            else:
                predictor = (0, left, up, (left + up) // 2)[filter_type]
            row[x] = (row[x] + predictor) & 255
        for x, rgb in points_by_row.get(y, ()):
            if bytes(row[x * channels:x * channels + 3]) != rgb:
                raise ValueError(f"DevTools screenshot color differs at {x},{y}")
        previous = row
    return len(image)


def case(run, install, url, name, mode, display, switches, experimental=False, cycles=3):
    directory = run / name
    directory.mkdir()
    env = os.environ.copy()
    for key in ("DISPLAY", "WAYLAND_DISPLAY", "WAYLAND_SOCKET", "XAUTHORITY"):
        env.pop(key, None)
    if display:
        env.update(display)
    if mode == "repeated":
        env["CEF_PINVOKE_TEST_CYCLES"] = str(cycles)
    if mode == "popup":
        url = url.removesuffix("index.html") + "popup.html"
    args = ([install / "PortableOffScreenSmoke", url, directory] if mode == "portable" else
            [install / "BrowserLifecycle", *switches, "--", mode, url, directory])
    report = dict(name=name, experimental=experimental, display=env.get("DISPLAY"), switches=switches,
                  forcedCleanup=False, children=[])
    start = time.monotonic()
    observed = {}
    with (directory / "stdout.log").open("wb") as stdout, (directory / "stderr.log").open("wb") as stderr:
        browser = subprocess.Popen(args, cwd=install, env=env, stdout=stdout, stderr=stderr, start_new_session=True)
        report["browserPid"] = browser.pid
        try:
            ready = directory / "ready.json"
            expects_browser = mode in ("dedicated-helper", "same-entry", "scaled", "sandboxed", "popup", "custom-scheme", "script-lifecycle")
            wait_limit = 180 if mode == "repeated" else 45
            while browser.poll() is None and not ready.is_file() and time.monotonic() - start < wait_limit:
                if experimental:
                    observed.update((row["pid"], row) for row in process_tree(browser.pid) if row["executable"])
                time.sleep(0.1)
            if expects_browser and ready.is_file():
                report["readiness"] = json.loads(ready.read_text())
                observed.update((row["pid"], row) for row in process_tree(browser.pid))
                renderer = observed.get(report["readiness"]["rendererPid"])
                exe = install / ("BrowserLifecycle" if mode == "same-entry" else "Backend.Subprocess")
                if not renderer or renderer["role"] != "renderer" or renderer["executable"] != str(exe):
                    raise RuntimeError(f"Handshake PID did not identify a renderer running {exe}")
                (directory / "processes-inspected").touch()
            if browser.wait(timeout=35) != 0:
                raise RuntimeError(f"Browser exited with status {browser.returncode}. See stderr.log and cef.log")
            if expects_browser:
                report["shutdown"] = json.loads((directory / "closed.json").read_text())
            if expects_browser or mode == "portable":
                scale = 2 if mode in ("scaled", "popup") else 1
                report["screenshotBytes"] = check_png(directory / "screenshot.png", 320 * scale, 240 * scale,
                                                      [(80 * scale, 120 * scale, b"\xdb\x34\x12"),
                                                       (240 * scale, 120 * scale, b"\x24\x68\xbc")])
            if mode == "portable":
                report["clipBytes"] = check_png(directory / "clip.png", 64, 40, [(32, 20, b"\xdb\x34\x12")])
                trace = (directory / "stderr.log").read_text(errors="replace")
                if "CEF Shutdown completed with 0 callback roots." not in trace:
                    raise RuntimeError("The portable host did not report a clean CEF Shutdown.")
                report["network"] = {name: json.loads((directory / f"{name}.json").read_text())
                                     for name in ("cookies", "requests", "resources")}
            if mode == "repeated":
                report["cycles"] = json.loads((directory / "cycles.json").read_text())
                if len(report["cycles"]["samples"]) != cycles:
                    raise ValueError(f"Expected {cycles} create/close cycles")
            end = time.monotonic() + 5
            while remaining := process_tree(browser.pid):
                if time.monotonic() >= end:
                    raise RuntimeError(f"CEF left {len(remaining)} child processes after shutdown")
                time.sleep(0.05)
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
    parser.add_argument("--experiments", action="store_true", help="Record zygote and display failure experiments")
    parser.add_argument("--stability", action="store_true", help="Run 20 cold starts and 100 create/close cycles")
    args = parser.parse_args()
    if host_rid() != RID:
        parser.error(f"{RID} requires a native Linux x64 execution environment")
    run = args.output.resolve() / uuid.uuid4().hex
    run.mkdir(parents=True)
    print(f"Integration results in {run}", flush=True)
    versions = json.loads((REPO / "eng" / "pinvoke" / "versions.lock.json").read_text(encoding="utf-8-sig"))
    install = publish(run, versions, REPO / "artifacts" / "cef-cache")
    sys.path.insert(0, str(PROJECT))
    from fixture_server import FixtureHandler

    with ThreadingHTTPServer(("127.0.0.1", 0), partial(FixtureHandler, directory=PROJECT / "fixture")) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        url = f"http://127.0.0.1:{server.server_port}/index.html"
        run_case = partial(case, run, install, url)
        try:
            with virtual_display(run) as display:
                x11 = ["--no-zygote", "--ozone-platform=x11"]
                reports = [run_case(mode, mode, display, x11) for mode in ("dedicated-helper", "same-entry", "script-lifecycle")]
                reports.append(run_case("custom-scheme", "custom-scheme", display, x11))
                reports.append(run_case("scale-two", "scaled", display, x11))
                reports.append(run_case("popup", "popup", display, x11))
                reports.append(run_case("headless", "dedicated-helper", None, ["--no-zygote", "--ozone-platform=headless"]))
                reports.append(run_case("portable", "portable", None, []))
                reports.extend(run_case(mode, mode, None, x11) for mode in ("missing-helper", "protocol-mismatch"))
                reports.append(run_case("utf8-argv", "utf8-argv", None, ["--probe=中文 空格", ""]))
                reports.append(run_case("repeated", "repeated", display, x11, cycles=100 if args.stability else 3))
                if args.stability:
                    reports.extend(run_case(f"cold-{number:02}", "dedicated-helper", display, x11) for number in range(1, 21))
                if args.experiments:
                    reports.append(run_case("zygote", "same-entry", display, ["--ozone-platform=x11"], experimental=True))
                    reports.append(run_case("namespace-sandbox", "sandboxed", display,
                                            ["--disable-setuid-sandbox", "--ozone-platform=x11"], experimental=True))
                    reports.append(run_case("x11-without-display", "dedicated-helper", None, x11, experimental=True))
        finally:
            server.shutdown()
            worker.join()
    report = dict(rid=RID, os=platform.platform(), distribution=platform.freedesktop_os_release(),
                  upstreamCommit=versions["upstreamCommit"], cefVersion=versions["cef"]["version"],
                  cefApiHash=versions["cef"]["distributions"][RID]["apiHash"], cases=reports)
    (run / "processes.json").write_text(json.dumps(report, indent=2) + "\n")
    return 0 if write_trx(run / "integration.trx", reports) else 1


if __name__ == "__main__":
    sys.exit(main())
