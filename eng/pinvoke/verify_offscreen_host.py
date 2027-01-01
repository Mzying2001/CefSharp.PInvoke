"""Run the net8 control and locked Common assemblies on the current RID."""

import csv
from functools import partial
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import argparse
import sys
from tempfile import TemporaryDirectory
import threading
import time
import uuid

from verify_linux_integration import REPO, get_distribution, host_rid, official_contract, sha256
from shared_offscreen import check_png, record_shared


def deploy(rid, run, common, native, runtime, business):
    project = REPO / "tests/Integration/OffScreenHost"
    main = run / "app"
    helper = main / "subprocess"
    options = ["-c", "Release", f"-p:CefRid={rid}", "--artifacts-path", run / "build"]
    if rid == "osx-arm64":
        options += ["--self-contained", "true", "-p:PublishSingleFile=true", "-p:DebugType=embedded"]
    subprocess.run(["dotnet", "publish", project, "-o", main, *options, f"-p:CefCommonDir={common}",
                    f"-p:CefRuntimeDir={runtime}", f"-p:CefSharedOffScreen={business}"], check=True)
    if rid == "osx-arm64":
        sys.path.insert(0, str(REPO / "packaging/Native/osx-arm64"))
        from bundle import assemble_bundle

        bridge = run / "libBackend.AppKit.dylib"
        subprocess.run(["xcrun", "clang++", "-std=c++20", "-fobjc-arc", "-dynamiclib", "-framework", "AppKit",
                        "-I", native, REPO / "src/Backend.Platform/MacAppKit.mm",
                        project / "PrintPanel.mm", "-o", bridge], check=True)
        return assemble_bundle(run, native, main, main, project.name, True, bridge)

    shutil.copytree(runtime.parent / "subprocess", helper)
    for root in (main, helper):
        for source in (native / "Release").iterdir():
            if source.suffix in (".dll", ".bin", ".json") or ".so" in source.name or source.name == "chrome-sandbox":
                shutil.copy2(source, root / source.name, follow_symlinks=False)
        shutil.copytree(native / "Resources", root, dirs_exist_ok=True, symlinks=True)
    return main / (project.name + (".exe" if rid.startswith("win-") else ""))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--rid", default=host_rid())
    rid = parser.parse_args().rid
    if rid != host_rid() and (host_rid(), rid) != ("win-x64", "win-x86"):
        parser.error(f"Cannot run {rid} on {host_rid()}")
    root = REPO / "artifacts/runtime" / rid / "offscreen-host"
    root.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=root) as stage:
        verify(rid, root / uuid.uuid4().hex, Path(stage))


def verify(rid, run, stage):
    versions = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8"))
    runtime = REPO / "artifacts/runtime" / rid / "Release/runtime"
    run.mkdir(parents=True)
    common = official_contract(stage, versions)
    native = get_distribution(rid, versions["cef"], REPO / "artifacts/cef-cache")
    if "CefSharedOffScreen" in os.environ:
        business = Path(os.environ["CefSharedOffScreen"]).resolve(strict=True)
    else:
        business = stage / "shared" / "SharedOffScreen.dll"
        subprocess.run(["dotnet", "build", REPO / "tests/Integration/SharedOffScreen", "-c", "Release",
                        "-o", business.parent, "--artifacts-path", stage / "shared-build"], check=True)
    app = deploy(rid, stage, common, native, runtime, business)
    expected = {name: sha256(directory / (name + ".dll")) for name, directory in (
        ("CefSharp", common), ("CefSharp.Core", common), ("CefSharp.Core.Runtime", runtime),
        ("CefSharp.BrowserSubprocess.Core", runtime), ("CefSharp.OffScreen", runtime.parent / "offscreen"))}
    environment = os.environ.copy()
    if rid == "osx-arm64" and environment.get("RUNNER_ENVIRONMENT") == "github-hosted":
        environment["CEF_PINVOKE_TEST_PRINT_PANEL"] = "1"
    options = []
    if rid.startswith("linux-"):
        environment.pop("DISPLAY", None)
        options.append("--managed")
    fixture = REPO / "tests/Integration/BrowserLifecycle"
    sys.path.insert(0, str(fixture))
    from fixture_server import FixtureHandler
    with ThreadingHTTPServer(("127.0.0.1", 0), partial(FixtureHandler, directory=fixture / "fixture")) as server:
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            exercise(app, run, expected, options, environment, f"http://127.0.0.1:{server.server_port}/index.html")
        finally:
            server.shutdown()
            worker.join()
    record_shared(run / "browser", rid, "console", dict(business=sha256(business),
                  control=expected["CefSharp.OffScreen"], runtime=expected["CefSharp.Core.Runtime"]),
                  callbacks=run / "callbacks" / "callbacks.json")
    profile = REPO / "contracts" / versions["contractProfile"] / "verified-members.json"
    for group in json.loads(profile.read_text(encoding="utf-8"))["portable"]:
        evidence = run / "browser" / group["evidence"]
        if not evidence.is_file() or not evidence.stat().st_size:
            raise ValueError(f"Missing OffScreen evidence for {group['members']}: {evidence}")
    print(f"OffScreen host passed on {rid}: {run}")


def windows_renderers(tasklist, app):
    # Windows can reuse a renderer PID while the remaining test browsers are still running.
    # CefSettingsBase uses the dedicated helper or the current executable for sandboxed children.
    images = {app.name.casefold(), "backend.subprocess.exe"}
    rows = list(csv.reader(tasklist.splitlines(), strict=True))
    if not rows or any(len(row) < 2 or not row[1].isdecimal() for row in rows):
        raise ValueError("Invalid Windows task list")
    return {row[1] for row in rows if row[0].casefold() in images}


def exercise(app, run, expected, options, environment, url):
    if host_rid().startswith("linux-"):
        subprocess.run(["xvfb-run", "-a", app, run / "display", url, *options, "--display-permissions"],
                       cwd=run, check=True, timeout=40, env=environment)
    subprocess.run([app, run / "renderer", url, *options, "--renderer-probe"], cwd=run,
                   check=True, timeout=45, env=environment)
    if host_rid().startswith("win-"):
        profile = run / "implicit" / "profile"
        profile.mkdir(parents=True)
        subprocess.run([app, run / "implicit", url, "--implicit", f"--user-data-dir={profile}"],
                       cwd=run, check=True, timeout=40, env=environment)
    subprocess.run([app, run / "pump", url, *options, "--callbacks", "--pump"], cwd=run, check=True, timeout=40, env=environment)
    subprocess.run([app, run / "callbacks", url, *options, "--callbacks"], cwd=run, check=True, timeout=60, env=environment)
    for mode in ("--cookie-write", "--cookie-read"):
        subprocess.run([app, run / "cookie-restart", url, *options, mode], cwd=run, check=True, timeout=40, env=environment)
    for case in ("throw", "browser"):
        output = run / case
        command = [app, output, url, *options]
        if case == "throw":
            command.append("--throw")
        # The full fixture creates dozens of isolated browsers and waits for native dialogs.
        # Keep the individual callback deadlines independent of the process watchdog.
        subprocess.run(command, cwd=run, check=True, timeout=150, env=environment)
        loaded = json.loads((output / "loaded.json").read_text(encoding="utf-8"))
        if {name: item["sha256"] for name, item in loaded.items()} != expected:
            raise ValueError(f"Unexpected loaded assemblies: {loaded}")
        log = (output / "runtime.log").read_text(encoding="utf-8")
        if "callback roots: 0" not in log or (case == "browser" and "CEF renderer " not in log):
            raise ValueError(f"Missing shutdown or renderer evidence: {log[-1000:]}")
        if case == "browser":
            if log.count("fixture close callback failure") != 1:
                raise ValueError("Expected a single contained lifespan callback failure")
            renderers = set(re.findall(r"CEF renderer (\d+) for browser", log))
            deadline = time.monotonic() + 5
            while renderers:
                if os.name == "nt":
                    running = subprocess.check_output(["tasklist", "/FO", "CSV", "/NH"], text=True, errors="replace")
                    live = windows_renderers(running, app)
                else:
                    live = set(subprocess.check_output(["ps", "-A", "-o", "pid="], text=True).split())
                renderers.intersection_update(live)
                if renderers and time.monotonic() >= deadline:
                    raise RuntimeError(f"Renderer processes survived shutdown: {renderers}")
                time.sleep(0.05)
    for name, width, height in (("view", 320, 240), ("red-clip", 64, 40)):
        check_png(run / "browser" / f"{name}.png", width, height, [(15, 15, bytes([255, 0, 0]))])


if __name__ == "__main__":
    main()
