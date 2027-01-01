"""Record runner diagnostics and replay the deployment matrix for a single CI run."""
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import sys

from product_version import version_base


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


LOCK = read(Path(__file__).with_name("versions.lock.json"))
RIDS = tuple(LOCK["cef"]["distributions"])


def require(condition, message):
    if not condition:
        raise ValueError(message)


def record(suite, rid, status):
    paths = [p for p in Path("artifacts").rglob("*") if p.suffix in (".log", ".dmp", ".core", ".ips")
             or p.name.endswith("-tree.json")]
    digest = LOCK["cef"]["distributions"][rid]
    report = dict(suite=suite, rid=rid, commit=os.environ["GITHUB_SHA"], run=os.environ["GITHUB_RUN_ID"],
                  upstreamCommit=LOCK["upstreamCommit"], cefVersion=LOCK["cef"]["version"],
                  apiHash=digest["apiHash"], distributionSha256=digest["sha256"], os=platform.platform(),
                  machine=platform.machine(), runnerArch=os.getenv("RUNNER_ARCH"),
                  display=os.getenv("DISPLAY") or ("Xvfb/headless" if rid.startswith("linux-") else "desktop"),
                  manifests={p.relative_to(run).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                             for run in Path("artifacts/runtime").glob(f"{rid}/packaging/*")
                             for p in run.rglob("publish-manifest.json")},
                  status=status, diagnostics=sorted(p.as_posix() for p in paths if p.is_file()))
    Path("environment.json").write_text(json.dumps(report, indent=2) + "\n")


def check_files(files, windows):
    require(files and len({f["path"] for f in files}) == len(files), "Empty or duplicate manifest")
    for entry in files:
        require(entry.get("attributes" if windows else "mode"), f"Missing permissions for {entry['path']}")
        if not windows and entry.get("target"):
            continue
        require(entry.get("source") and re.fullmatch("[0-9a-fA-F]{64}", entry["sha256"]),
                f"Missing hash or origin for {entry['path']}")


def macos_processes(rows, manifests):
    require(len(rows) == len(manifests) and {row["mode"]: row["manifest"] for row in rows} == manifests,
            "Mismatched macOS process reports and deployment manifests")
    for row in rows:
        process = row["process"]
        renderers = [child for child in process["children"] if child["role"] == "renderer"]
        require(process["outcome"] == "Passed" and process["browserExitCode"] == process["remainingHelpers"] == 0
                and process["forcedCleanup"] is False and process["sandboxEnabled"] is True
                and "--use-mock-keychain" in process["switches"] and renderers
                and all(child["seatbeltClient"] is True for child in renderers),
                f'Invalid macOS preview process evidence for {row["mode"]}')


def windows_deployment(data):
    configuration = data["configuration"]
    process = data["process"]
    paths = {entry["path"] for entry in data["publishedFiles"]}
    prefix = "managed/" if configuration == "Release" else ""
    console = data["framework"] == "net8.0" and data["directPackage"] == "CefSharp.PInvoke.OffScreen"
    require((console or data["framework"] == "net8.0-windows7.0") and process["exitCode"] == 0 and process["javascript"] == "页面 42"
            and {p for p in paths if p.endswith("CefSharp.Core.Runtime.dll")} == {prefix + "CefSharp.Core.Runtime.dll"}
            and "subprocess/libcef.dll" in paths, "Incomplete Windows deployment")
    renderer = process["rendererPath"].replace("\\", "/")
    if configuration == "Release":
        name = renderer.rsplit("/", 1)[-1]
        require(process["restrictedRenderer"] and name in paths and name + ".cef" in paths
                and "managed/" + Path(name).stem + ".dll" in paths, "Missing sandboxed Windows entry")
    else:
        require(configuration == "Debug" and renderer.endswith("/subprocess/Backend.Subprocess.exe"),
                "Wrong Debug helper")
    return ("CefSharp.PInvoke.Console" if console else data["directPackage"]), configuration


def deployment(root, rid, version, digests):
    windows = rid.startswith("win-")
    reports = list(root.rglob("publish-manifest.json"))
    contract, = root.rglob("package-contract.json")
    require({p.relative_to(contract.parent).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
             for p in reports} == digests, f"Manifest digest mismatch for {rid}")
    check = read(contract)
    require(check["status"] == "passed" and rid in check["rids"] and check["packageVersion"] == version and
            check["profile"] == LOCK["contractProfile"] and check["helperProtocolVersion"] == LOCK["helperProtocolVersion"],
            f"Package contract mismatch for {rid}")
    expected = ({("CefSharp.PInvoke." + n, c) for n in ("Wpf", "WinForms", "OffScreen", "Console") for c in ("Debug", "Release")} if windows else
                {"framework", "framework-single", "self-contained", "self-contained-single"})
    manifests = {}
    for path in reports:
        data = read(path)
        mode = windows_deployment(data) if windows else data["mode"]
        expected.remove(mode)
        manifests[mode] = path.relative_to(contract.parent).as_posix()
        actual = data["packageVersion"] if windows else data["directPackage"].split("/")[1]
        require(data["status"] == "passed" and actual == version and data["rid"] == rid and
                data["upstreamCommit"] == LOCK["upstreamCommit"] and data["officialVersion"] == LOCK["officialVersion"],
                f"Inconsistent deployment {path}")
        check_files(data["publishedFiles"], windows)
    require(not expected, f"Missing deployments {expected}")
    folder = contract.parent
    processes = read(folder / "deployment-report.json")
    require(len(processes) == len(reports), f"Missing process evidence for {rid}")
    if rid == "osx-arm64":
        macos_processes(processes, manifests)
    failures = read(folder / "failure-report.json")
    cases = {"missing-library", "missing-helper", "corrupt-resource", "wrong-api", "wrong-helper"}
    if rid == "osx-arm64":
        cases.add("broken-signature")
    if not windows:
        cases.add("intact")
    require(sorted(f["scenario"] for f in failures) == sorted(cases)
            and all((f["exitCode"] == 0) == (f["scenario"] == "intact") for f in failures),
            f"Invalid failure cases for {rid}")
    conflicts = read(folder / "conflict-report.json")
    scenarios = {"direct", "transitive", "wrong-rid"}
    valid = {"recomposed"}
    if windows:
        scenarios.update({"official", "official-direct", "missing-native", "other-native", "multiple-native", "wrong-architecture", "wrong-version", "missing-rid", "wrong-platform"})
        valid.update({"library", "multi-control", "repaired"})
    for case in conflicts:
        require((case["exitCode"] == 0) == (case["scenario"] in valid), "Unexpected dependency result")
    require(sorted((c["scenario"], c["command"]) for c in conflicts) ==
            sorted((s, command) for s in scenarios | valid for command in ("build", "publish")), "Incomplete conflict tests")
    return dict(deployments=len(reports), failures=len(failures), dependencies=len(conflicts))


def packaged_controls(root, sha, version, rid="win-x64"):
    gui_path, = (root / f"switch-{rid}-Wpf").rglob("gui.json")
    gui = read(gui_path)
    comparisons = read(gui_path.with_name("contracts.json"))
    require(gui["commit"] == comparisons["commit"] == sha and gui["packageVersion"] == version and
            gui["renderer"] == "WindowsControls.exe" and gui["exitCode"] == gui["remainingHelpers"] == 0 and
            not gui["forcedCleanup"] and gui["official"]["checks"] == gui["replacement"]["checks"] and
            comparisons["passed"] is True, "Incomplete packaged Windows controls comparison")
    return gui_path


def verify_process(abi, rid):
    host = "win-x64" if rid == "win-x86" else rid
    require(abi.get("rid") == rid and abi.get("hostRid") == host
            and abi.get("processArchitecture") == rid.split("-")[1]
            and abi.get("pointerSize") == (4 if rid == "win-x86" else 8),
            f"Wrong ABI host or process architecture for {rid}")


def verify_feed(contract, sha, run, packages):
    version = contract["packageVersion"]
    names = {"Common", "Runtime", "Wpf", "WinForms", "OffScreen"} | {"Native." + rid for rid in RIDS}
    require(contract["commit"] == sha and contract["configuration"] == "Release"
            and re.fullmatch(re.escape(version_base(LOCK) + "-candidate." + run) + r"\.[1-9]\d*", version)
            and sorted(contract.get("rids", [])) == sorted(RIDS)
            and set(contract.get("runtimeHashes", {})) == set(RIDS)
            and all(re.fullmatch("[0-9a-f]{64}", value) for value in contract["runtimeHashes"].values())
            and contract["packages"] == packages
            and set(packages) == {f"CefSharp.PInvoke.{name}.{version}.nupkg" for name in names}
            and all(re.fullmatch("[0-9a-f]{64}", value) for value in packages.values()), "Mixed or incomplete feed")


def summarize(root, sha, run):
    host = read(root / "host-verification.json")
    require(host["commit"] == sha, "Mixed host commits")
    version = host["packageVersion"]
    gui_paths = {r: packaged_controls(root, sha, version, r) for r in RIDS if r.startswith("win-")}
    jobs = {(s, r) for s in ("packaging", "native", "gui", "stability") for r in RIDS}
    jobs.update(("switch-" + control, rid) for rid in RIDS if rid.startswith("win-")
                for control in ("Wpf", "WinForms", "OffScreen"))
    digests = {}
    for path in root.glob("environment-*/environment.json"):
        env = read(path)
        job = env["suite"], env["rid"]
        require(job in jobs and path.parent.name == "environment-" + "-".join(job), f"Unexpected job {path}")
        jobs.remove(job)
        if env["suite"] == "packaging":
            digests[env["rid"]] = env["manifests"]
        dist = LOCK["cef"]["distributions"][env["rid"]]
        require(env["commit"] == sha and env["run"] == run and env["status"] == "success" and
                env["apiHash"] == dist["apiHash"] and env["distributionSha256"] == dist["sha256"] and
                env["upstreamCommit"] == LOCK["upstreamCommit"], f"Inconsistent job {path}")
    require(not jobs, f"Missing runner diagnostics {jobs}")
    for rid in RIDS:
        verify_process(read(root / f"abi-{rid}/abi.json"), rid)
        path, = (root / f"packaging-{rid}").rglob("package-contract.json")
        verify_feed(read(path), sha, run, host["windowsPackages"])
    results = {rid: deployment(root / ("packaging-" + rid), rid, version, digests[rid])
               for rid in RIDS}
    hashes = {p.relative_to(root).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
              for p in root.rglob("*") if p.is_file() and p.suffix in (".json", ".jsonl", ".log", ".trx")
              and p.name != "release-verification.json"}
    return dict(commit=sha, run=run, packageVersion=version, packaging=results, sha256=hashes,
                packagedControls={r: p.relative_to(root).as_posix() for r, p in gui_paths.items()},
                macOSPreview=dict(signing="ad hoc", keychain="mock", sandbox="Seatbelt"),
                deferred=["macOS distribution signing", "macOS Keychain upgrade"], publish=False)


if __name__ == "__main__":
    if sys.argv[1] == "record":
        record(*sys.argv[2:])
    else:
        folder = Path(sys.argv[2])
        report = summarize(folder, *sys.argv[3:])
        (folder / "release-verification.json").write_text(json.dumps(report, indent=2) + "\n")
