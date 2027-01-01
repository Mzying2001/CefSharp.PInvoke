"""Launch isolated copies of the published OffScreen consumer with one broken asset each."""

from contextlib import contextmanager
import json
import os
import plistlib
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import threading

REPO = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(REPO / "tools/AbiProbe"))
from verify import generate, get_distribution, sha256
sys.path.insert(0, str(REPO / "packaging/Native/osx-arm64"))
from bundle import set_apphost_uuid, sign_bundle

APP = "OffScreenConsumer"


def incompatible_helper(work, rid, bindings, dist):
    if rid != "osx-arm64":
        # The sandbox helper is native. Change the handshake in a private build only.
        native = work / "src/Backend.Renderer/Native"
        shutil.copytree(REPO / "src/Backend.Renderer/Native", native)
        shutil.copy2(REPO / "src/Backend.Renderer/binding.js", native.parent)
        source = native / "Renderer.cpp"
        text = source.read_text()
        marker = "list->set_int(list, 0, protocol);"
        if text.count(marker) != 1:
            raise ValueError("Expected one native handshake")
        source.write_text(text.replace(marker, "list->set_int(list, 0, kind ? protocol : protocol - 1);"))
        lock = REPO / "eng/pinvoke/versions.lock.json"
        (work / "eng/pinvoke").mkdir(parents=True)
        shutil.copy2(lock, work / "eng/pinvoke")
        version = json.loads(lock.read_text(encoding="utf-8-sig"))["helperProtocolVersion"]
        output = work / "bad"
        output.mkdir()
        if rid.startswith("win-"):
            script = work / "packaging/Windows"
            script.mkdir(parents=True)
            for name in ("build-bootstrap.ps1", "Bootstrap.cpp"):
                shutil.copy2(REPO / "packaging/Windows" / name, script)
            subprocess.run(["pwsh", "-File", script / "build-bootstrap.ps1", output, dist, rid], check=True)
        else:
            subprocess.run([sys.executable, "-B", native / "embed.py", output / "Scripts.h"], check=True)
            subprocess.run(["clang++", "-std=c++17", "-I", dist, "-I", output, native / "Renderer.cpp",
                            "-L", dist / "Release", "-lcef", "-Wl,-rpath,$ORIGIN", "-o", output / "Backend.Subprocess"], check=True)
        return output, f"Renderer protocol version mismatch. Expected {version}, got {version - 1}."

    # Change only the handshake sent by a private test build, never the production sources.
    source_root = work / "src"
    source_root.mkdir()
    shutil.copy2(REPO / "src/WindowsRuntimeSigning.props", source_root)
    (work / "packaging").mkdir()
    shutil.copy2(REPO / "packaging/PackageIcon.props", work / "packaging")
    for project in (REPO / "src").glob("Backend.*"):
        if project.is_dir():
            shutil.copytree(project, source_root / project.name, ignore=shutil.ignore_patterns("bin", "obj"))
    source = source_root / "Backend.Renderer/CefRenderer.cs"
    text = source.read_text()
    marker = "RendererReadyMessage.Create(RendererReadyMessage.Version,"
    if text.count(marker) != 1:
        raise ValueError("Expected one renderer handshake")
    source.write_text(text.replace(marker, marker[:-1] + " - 1,"))
    version = int(re.search(r"const int Version = (\d+);", (source_root / "Backend.Ipc/RendererReadyMessage.cs").read_text())[1])
    options = [] if rid.startswith("win-") else ["--self-contained", "true", "-p:PublishSingleFile=true"]
    subprocess.run(["dotnet", "publish", source_root / "Backend.Subprocess", "-c", "Release", "-o", work / "bad",
                    f"-p:CefRid={rid}", f"-p:CefBindings={bindings}", "-p:DebugType=embedded", *options], check=True)
    return work / "bad", f"Renderer protocol version mismatch. Expected {version}, got {version - 1}."


def execute(command, directory, expected):
    with (directory / "diagnostic.log").open("wb") as output:
        process = subprocess.Popen(command, cwd=directory, stdout=output, stderr=subprocess.STDOUT,
                                   start_new_session=os.name != "nt")
        if sys.platform == "darwin" and directory.name == "wrong-helper":
            sys.path.insert(0, str(REPO / "eng/pinvoke"))
            from verify_macos_integration import sample_slow_shutdown
            threading.Thread(target=sample_slow_shutdown, args=(process, directory, directory / "diagnostic.log"),
                             daemon=True).start()
        try:
            code = process.wait(timeout=45)
        except subprocess.TimeoutExpired:
            if os.name == "nt":
                tree = ["pwsh", "-NoProfile", "-Command", f"Get-CimInstance Win32_Process | Where-Object "
                        f"{{ $_.ParentProcessId -eq {process.pid} }} | Select-Object ProcessId,ParentProcessId,Name"]
            else:
                tree = ["ps", "-eo", "pid,ppid,pgid,comm"]
            snapshot = subprocess.run(tree, capture_output=True, text=True, errors="replace")
            (directory / "failure-tree.json").write_text(json.dumps(dict(pid=process.pid, tree=snapshot.stdout)))
            if os.name == "nt":
                subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], check=False)
            else:
                os.killpg(process.pid, signal.SIGKILL)
            process.wait()
            raise
    if os.name == "nt":
        # The sandboxed child uses the same executable and can briefly outlive the browser.
        script = """
        $ErrorActionPreference = 'Stop'
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        do {
            $children = @(Get-CimInstance Win32_Process -Filter "Name='PackageConsumer.exe'" |
                Where-Object { $_.ParentProcessId -eq $env:TEST_BROWSER_PID -or $_.ExecutablePath -eq $env:TEST_BROWSER_EXE })
            if (!$children.Count) { break }
            Start-Sleep -Milliseconds 100
        } while ($deadline.Elapsed.TotalSeconds -lt 5)
        if ($children.Count) {
            $children | Select-Object ProcessId, ParentProcessId, Name | ConvertTo-Json -AsArray
        }
        """
        tree = subprocess.check_output(["pwsh", "-NoProfile", "-Command", script], text=True,
                                       env=dict(os.environ, TEST_BROWSER_PID=str(process.pid),
                                                TEST_BROWSER_EXE=str(command[0])))
        if tree.strip():
            (directory / "failure-tree.json").write_text(tree, encoding="utf-8")
            raise RuntimeError(f"Orphan processes after {directory.name}: {tree}")
    else:
        # An exited parent can still have helpers in its process group writing logs.
        deadline = time.monotonic() + 5
        while True:
            try:
                os.killpg(process.pid, 0)
            except ProcessLookupError:
                break
            table = subprocess.check_output(["ps", "-eo", "pid=,ppid=,pgid=,state=,comm="], text=True)
            children = [line for line in table.splitlines() if line.split()[2] == str(process.pid)
                        and not line.split()[3].startswith("Z")]
            if not children:
                break
            if time.monotonic() >= deadline:
                (directory / "failure-tree.json").write_text(json.dumps(children))
                os.killpg(process.pid, signal.SIGKILL)
                raise RuntimeError(f"Orphan processes after {directory.name}: {children}")
            time.sleep(0.1)
    log = (directory / "diagnostic.log").read_text(encoding="utf-8", errors="replace")
    expected_code = 0 if directory.name == "intact" else 1
    if code != expected_code or not all(value in log for value in expected):
        raise ValueError(f"{directory.name} expected exit {expected_code} and {expected}, got {code}: {log[-2400:]}")
    return dict(scenario=directory.name, exitCode=code, expected=expected, diagnostic=log[:2400])


@contextmanager
def deployment_copy(work):
    temporary = tempfile.TemporaryDirectory(dir=work)
    try:
        yield temporary.name
    finally:
        # Windows can still hold the image after all processes have exited.
        deadline = time.monotonic() + 5
        while True:
            try:
                temporary.cleanup()
                break
            except PermissionError:
                if os.name != "nt" or time.monotonic() >= deadline:
                    raise
                time.sleep(0.1)


def verify(run, rid, published, work):
    windows, mac = rid.startswith("win-"), rid == "osx-arm64"
    cef = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))["cef"]
    dist = get_distribution(rid, cef, REPO / "artifacts/cef-cache")
    bindings = REPO / "artifacts" / rid / "generated"
    generate(rid, cef, dist, bindings)
    bad, mismatch = incompatible_helper(work, rid, bindings, dist)
    invalid = work / ("invalid.dll" if windows else "invalid.dylib" if mac else "invalid.so")
    subprocess.run(["clang", "-target", cef["distributions"][rid]["triple"], "-dynamiclib" if mac else "-shared", f"-DCEF_API_VERSION={cef['apiVersion']}",
                    "-I", dist, REPO / "tools/AbiProbe/wrong_hash.c", "-o", invalid], check=True)
    reports = []
    cases = ["missing-library", "missing-helper", "corrupt-resource", "wrong-api", "wrong-helper"]
    if not windows:
        cases.insert(0, "intact")
    if mac:
        cases.append("broken-signature")
    for case in cases:
        directory = run / "failures" / case
        directory.mkdir(parents=True, exist_ok=True)
        print(f"Checking {rid} {case}", flush=True)
        with deployment_copy(work) as temp:
            root = Path(temp) / "浏览器 发布"
            shutil.copytree(published, root, symlinks=True)
            native = root / "subprocess" if windows else root
            library = native / ("libcef.dll" if windows else "libcef.so")
            helper = root / ("PackageConsumer.exe.cef" if windows else "Backend.Subprocess")
            data = native / "icudtl.dat"
            app = root / ("PackageConsumer.exe" if windows else APP)
            if mac:
                bundle = root / f"{APP}.app"
                app = bundle / "Contents/MacOS" / APP
                frameworks = bundle / "Contents/Frameworks"
                framework = frameworks / "Chromium Embedded Framework.framework"
                library = framework / "Chromium Embedded Framework"
                data = framework / "Resources/icudtl.dat"
                role = f"{APP} Helper (Renderer)"
                renderer = frameworks / f"{role}.app"
                helper = renderer / "Contents/MacOS" / role
            command = [app] if windows else [app, "deployment-probe", directory]
            if mac:
                # Match the packaged browser run, including its direct connection settings.
                command[1:1] = ["--no-proxy-server", "--use-mock-keychain", "--"]
            if case == "intact":
                expected = ["CEF renderer ", " for browser ", "CEF Shutdown on native thread", "callback roots: 0."]
            elif case == "missing-library":
                library.unlink()
                expected = [rid, str(library), "CEF load failed"]
            elif case == "missing-helper":
                helper.unlink()
                expected = [rid, str(helper), "subprocess apphost is missing"]
            elif case == "corrupt-resource":
                digest = sha256(data)
                data.write_bytes(b"damaged ICU data")
                expected = [rid, str(data), digest, sha256(data)]
            elif case == "wrong-api":
                library.unlink()
                shutil.copy2(invalid, library)
                expected = [rid, str(library), "Actual API", "wrong-hash-for-test", cef["distributions"][rid]["apiHash"]]
            elif case == "wrong-helper":
                if windows:
                    shutil.copy2(bad / "Bootstrap.dll", root / "PackageConsumer.dll")
                else:
                    helper.unlink()
                    shutil.copy2(bad / "Backend.Subprocess", helper)
                if mac:
                    info = plistlib.loads((renderer / "Contents/Info.plist").read_bytes())
                    set_apphost_uuid(helper, info["CFBundleIdentifier"])
                    sign_bundle(renderer)
                    subprocess.run(["codesign", "--verify", "--strict", renderer], check=True)
                    sign_bundle(bundle)
                    subprocess.run(["codesign", "--verify", "--strict", bundle], check=True)
                expected = [rid, mismatch, "callback roots: 0"]
            else:
                sidecar = bundle / "Contents/Resources" / f"{APP}.runtimeconfig.json"
                sidecar.write_bytes(b"damaged")
                command = ["codesign", "--verify", "--verbose=2", "--strict", bundle]
                expected = ["runtimeconfig.json"]
            reports.append(execute(command, directory, expected))
            (run / "failure-report.json").write_text(json.dumps(reports, indent=2) + "\n")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as temp:
        verify(Path(sys.argv[1]).resolve(), sys.argv[2], Path(sys.argv[3]).resolve(), Path(temp).resolve())
