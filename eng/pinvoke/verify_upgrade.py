"""Verify the locked inputs and evidence for a single candidate."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess

from compare_versions import ROOT, snapshot


def require(condition, message):
    if not condition:
        raise ValueError(message)


def verify_abi(manifest, rid, abi):
    distribution = manifest["distributions"][rid]
    require(abi["rid"] == rid and abi.get("processArchitecture") == rid.split("-")[1]
            and abi.get("pointerSize") == (4 if rid == "win-x86" else 8)
            and abi["apiVersion"] == manifest["apiVersion"]
            and abi["cefVersion"] == manifest["cefVersion"] and abi["apiHash"] == distribution["apiHash"]
            and abi["generation"]["distributionSha256"] == distribution["sha256"]
            and abi["bindingsSha256"] == manifest["bindings"][rid]
            and abi["packageSmoke"]["package"] == f'CefSharp.PInvoke.Core.{rid}.{manifest["backendVersion"]}.nupkg',
            f"Unexpected native combination on {rid}")


def verify_package(manifest, rid, contract):
    require(contract["status"] == "passed" and rid in contract["rids"]
            and contract["packageVersion"] == manifest["packageVersion"]
            and contract["profile"] == manifest["contractProfile"]
            and contract["helperProtocolVersion"] == manifest["helperProtocolVersion"],
            f"Unexpected package or helper protocol on {rid}")
    for package in manifest["officialPackages"]:
        for path, digest in package["assets"].items():
            if (path.startswith("runtimes/win-x64/lib/net6.0/") and Path(path).name in ("CefSharp.dll", "CefSharp.Core.dll")):
                require(contract["assemblies"][Path(path).name] == digest, f"Changed original facade {path}")


def verify_deployment(manifest, rid, row):
    require(row["rid"] == rid and row["officialVersion"] == manifest["officialVersion"]
            and row["upstreamCommit"] == manifest["upstreamCommit"] and row["status"] == "passed",
            f"Wrong deployment on {rid}")
    files = {a["path"]: a for a in row["publishedFiles"]}
    if rid.startswith("win-"):
        native = manifest["nativePackages"][rid]["ridAssets"][rid][f"runtimes/{rid}/native/libcef.dll"]
        require(files["subprocess/libcef.dll"]["sha256"].lower() == native, "Mixed Windows CEF")
        if row.get("framework") == "net8.0-windows7.0":
            control = row["directPackage"].split(".")[-1]
            name = f"CefSharp.{control}.dll"
            path = "lib/net6.0-windows7.0/" + name
            expected, = [p["assets"][path] for p in manifest["officialPackages"] if path in p["assets"]]
            actual, = [a for p, a in files.items() if Path(p).name == name]
            require(actual["sha256"].lower() == expected, f"Changed desktop control {name}")
        helper = "subprocess/Backend.Subprocess.exe"
    elif rid.startswith("linux-"):
        origin = row["nativeOrigin"]
        require(origin["distributionSha256"] == manifest["distributions"][rid]["sha256"]
                and files["libcef.so"]["sha256"] == origin["packagedSha256"], "Mixed Linux CEF")
        helper = "Backend.Subprocess"
    else:
        helper, = [path for path in files if path.endswith(" Helper") and " Helper.app/Contents/MacOS/" in path]
    require(files[helper]["source"].startswith("CefSharp.PInvoke."), f"Unknown helper source on {rid}")
    for asset in files.values():
        source = asset.get("source", "")
        if source.startswith("CefSharp.PInvoke."):
            require(source.split("/")[1] == manifest["packageVersion"], f'Mixed asset {asset["path"]}')


def evidence(folder, manifest):
    release = json.loads((folder / "release-verification.json").read_bytes())
    commit = release["commit"]
    require(release["packageVersion"] == manifest["packageVersion"] and release["publish"] is False,
            f"Unexpected candidate in {folder}")

    def read(name):
        require(name in release["sha256"], f"Unverified evidence {name}")
        return json.loads((folder / name).read_bytes())

    # All archived paths must be relative to the extracted run directory.
    for name in release["sha256"]:
        path = (folder / name).resolve()
        require(path.is_relative_to(folder.resolve()), f"Invalid evidence path {name}")
        require(hashlib.sha256(path.read_bytes()).hexdigest() == release["sha256"][name], f"Modified evidence {name}")
    host = read("host-verification.json")
    require(host["commit"] == commit and all(host[k] == manifest[k] for k in (
        "officialVersion", "packageVersion", "upstreamCommit", "cefVersion", "apiVersion")), "Mixed host reports")
    windows = host["windows"]
    expected = [(rid, host) for rid in manifest["distributions"] if rid.startswith("win-")
                for host in ("OffScreen", "WinForms", "Wpf")]
    require(sorted((item["rid"], item["host"]) for item in windows) == sorted(expected), "Incomplete Windows matrix")
    observations = {}
    for item in windows:
        switch = read(item["report"])
        require(item["status"] == item["rollback"] == switch["status"] == "passed"
                and item["plugin"] == ("frozen" if item["rid"] == "win-x64" else "rebuilt-" + item["rid"])
                and switch["rid"] == item["rid"] and switch["commit"] == commit
                and switch["packageVersion"] == manifest["packageVersion"], "Incomplete Switch evidence")
        browser = switch["hosts"][item["host"]]["official"]["browser"]
        observations.setdefault(item["rid"], {})[item["host"]] = dict(defaults=browser["defaults"], javascript=browser["javascript"],
                                           events=browser["samples"][0]["Events"], plugin=browser["plugin"])
        for assembly in browser["assemblies"]:
            name = assembly["FullName"]
            require(f'Version={manifest["officialVersion"]}.0,' in name, f"Unexpected identity {name}")
        item["officialAssemblyFullName"] = [a["FullName"] for a in browser["assemblies"]]
    for rid in manifest["distributions"]:
        count = 8 if rid.startswith("win-") else 4
        verify_abi(manifest, rid, read(f"abi-{rid}/abi.json"))
        paths = [p for p in release["sha256"] if p.startswith(f"packaging-{rid}/")]
        contract, = [p for p in paths if p.endswith("/package-contract.json")]
        check = read(contract)
        require(check["commit"] == commit and check["lock"] == manifest["candidateLock"]
                and check["packages"] == host["windowsPackages"], f"Mixed candidate on {rid}")
        verify_package(manifest, rid, check)
        binding, = [p for p in release["sha256"] if p.startswith(f"runtime-contracts-{rid}/")
                    and p.endswith("/runtime-binding.json")]
        verify_binding(read(binding), rid, commit, json.loads(
            (ROOT / "contracts" / manifest["contractProfile"] / "runtime-gaps.json").read_bytes()))
        deployments = [read(p) for p in paths if p.endswith("/publish-manifest.json")]
        require(len(deployments) == count == release["packaging"][rid]["deployments"], f"Missing deployments on {rid}")
        for row in deployments:
            verify_deployment(manifest, rid, row)
    return dict(run=release["run"], commit=commit, windows=windows, packaging=release["packaging"],
                originalFacades="verified", portable="net8.0 OffScreen", deferred=release["deferred"],
                officialBehavior=observations, verifiedDigests=len(release["sha256"]))


def verify_binding(report, rid, commit, gaps):
    require(report["status"] == "passed" and report["rid"] == rid and report["commit"] == commit,
            f"Mixed binding evidence on {rid}")
    expected = sorted((g["caller"], m["token"], m["signature"]) for g in gaps if rid in g["rids"]
                      for m in g["members"])
    actual = sorted((caller["assembly"], ref["token"], ref["signature"])
                    for caller in report["production"]["references"] for ref in caller["references"]
                    if not ref["target"])
    require(actual == expected and len(actual) == report["productionUnresolvedReferences"],
            f"Unexpected unresolved references on {rid}")


def verify_business(paths, manifests, commits):
    rows = []
    sources = checks = None
    for path, manifest, commit in zip(paths, manifests, commits, strict=True):
        result = json.loads(path.read_bytes())
        phases = result["phases"]
        require(result["commit"] == commit, f"Mixed consumer commit in {path}")
        require(result["consumerCommit"] == manifest["consumerCommit"]
                and result["packageVersion"] == manifest["packageVersion"]
                and phases["official"]["restoreGraph"] == phases["restored"]["restoreGraph"],
                f"Unexpected consumer or restore graph in {path}")
        if sources is None:
            sources = phases["official"]["sourceSha256"]
            checks = phases["official"]["checks"]
        for phase in ("official", "replacement", "restored"):
            row = phases[phase]
            provider = "CefSharp.PInvoke.Wpf/" + manifest["packageVersion"] if phase == "replacement" else (
                "CefSharp.Wpf.NETCore/" + manifest["officialVersion"])
            require(provider in row["restoreGraph"], f"Wrong provider in {path} ({phase})")
            require(row["passed"] and row["exitCode"] == 0 and row["sourceSha256"] == sources and sources
                    and row["checks"] == checks and checks and all(value is True for value in checks.values())
                    and row["environment"]["cefSharpVersion"] == manifest["officialVersion"] + ".0",
                    f"Consumer difference in {path} ({phase})")
        rows.append(dict(commit=result["commit"], packageVersion=result["packageVersion"],
                         reportSha256=hashlib.sha256(path.read_bytes()).hexdigest()))
    return dict(reports=rows, files=len(sources), checks=len(checks), changedSources=[])


def verify(folder, business=None):
    release = json.loads((folder / "release-verification.json").read_bytes())
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    require(release["commit"] == commit, "Check out the candidate commit before replay")
    locked = snapshot("HEAD")
    require(locked == snapshot(), "Uncommitted contract changes")
    manifest = locked[0]
    version = release["packageVersion"]
    base = manifest["packageVersion"].split("-", 1)[0]
    require(version.startswith(f'{base}-candidate.{release["run"]}.'),
            "Wrong candidate version")
    manifest["packageVersion"] = version
    result = evidence(folder, manifest)
    if business:
        host = json.loads((folder / "host-verification.json").read_bytes())
        require(json.loads(business.read_bytes())["packages"] == host["windowsPackages"], "Mixed business feed")
        result["business"] = verify_business([business], [manifest], [commit])
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--business", type=Path)
    args = parser.parse_args()
    result = verify(args.folder, args.business)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
