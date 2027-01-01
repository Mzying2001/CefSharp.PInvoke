"""Check the selected .NETCore graph, deployed bytes and reproducible desktop observations."""
import json
from pathlib import Path
import sys

from verify_report import BASELINE, FIXTURES, INPUTS, LOCKED, PROJECTS, VERSIONS, check_hash, read, require, sha


def deployment(root, control, rid="win-x64"):
    project = PROJECTS[control]
    source = root / "source"
    publish = root / "deployment"
    inputs = INPUTS.copy()
    if rid != "win-x64":
        inputs["OfficialFixture/plugins/FrozenPlugin.dll"] = sha(root / "plugin/FrozenPlugin.dll")
        inputs[f"{project}/packages.lock.json"] = sha(source / project / "packages.lock.json")
    for name, digest in inputs.items():
        check_hash(source / name, digest)
    assets = read(source / project / "obj/project.assets.json")
    target = assets["targets"][f"net8.0-windows7.0/{rid}"]
    deps = read(publish / (project + ".deps.json"))
    runtime = deps["targets"][deps["runtimeTarget"]["name"]]
    common = "CefSharp.Common.NETCore"
    entry = f"CefSharp.{control}.NETCore"
    direct = {entry, common} if control == "Wpf" else {entry}
    framework = assets["project"]["frameworks"]["net8.0-windows7.0"]
    require(set(framework["dependencies"]) == direct, "Unexpected direct packages")
    ids = (common, entry, "chromiumembeddedframework.runtime", f"chromiumembeddedframework.runtime.{rid}")
    expected = {f"{key}/{LOCKED[key]['version']}" for key in ids}
    require(set(target) == expected and set(runtime) == expected | {project + "/1.0.0"}, "Unexpected dependency graph")
    files = {}
    for key in ids:
        package = LOCKED[key]
        identity = key + "/" + package["version"]
        members = (package["sharedAssets"] | package["ridAssets"].get(rid, {}))
        compile_files = {name for name in members if name.startswith("ref/")}
        require(set(target[identity].get("compile", {})) == compile_files, f"Unexpected ref for {identity}")
        for kind in ("runtime", "native"):
            selected = set(target[identity].get(kind, {}))
            require(selected == set(runtime[identity].get(kind, {})), f"Unexpected {kind} for {key}")
            require(selected <= members.keys(), f"Unlocked {kind} for {key}")
        for member, digest in members.items():
            if member.startswith("ref/") or member.endswith(".xml"):
                continue
            name = member.removeprefix(f"CEF/{rid}/") if member.startswith("CEF/") else Path(member).name
            if member.endswith(".dll") and "/native/" not in member:
                require(member in runtime[identity]["runtime"], f"Missing runtime selection for {name}")
            check_hash(publish / name, digest)
            if name in files:
                require(files[name]["sha256"] == digest, f"Conflicting asset {name}")
                continue
            files[name] = dict(package=key, version=package["version"], source=member, sha256=digest)
    check_hash(publish / "plugins/FrozenPlugin.dll", inputs["OfficialFixture/plugins/FrozenPlugin.dll"])
    check_hash(publish / "Fixture.html", INPUTS["OfficialFixture/Fixture.html"])
    installed = {p.relative_to(publish).as_posix() for p in publish.rglob("*") if p.is_file() and p.suffix != ".pdb"}
    app = {project + suffix for suffix in (".dll", ".exe", ".deps.json", ".runtimeconfig.json")}
    require(installed == files.keys() | app | {"Fixture.html", "plugins/FrozenPlugin.dll"}, "Unexpected deployment files")
    result = dict(control=control, sourceSha256=inputs, rid=rid, restoreGraph=target, files=files,
                  depsSha256=sha(publish / (project + ".deps.json")))
    if control == "Wpf":
        baml, = (source / project / "obj").rglob("*.baml")
        result["bamlSha256"] = sha(baml)
    (root / "deployment.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")


def smoke(root, control):
    result = read(root / "smoke/browser.json")
    processes = read(root / "smoke/processes.json")
    expected = {"Wpf": ["initialized", "navigation", "firstPaintObserved"],
                "WinForms": ["childResized", "navigation"], "OffScreen": ["bitmap", "navigation"]}
    events = expected[control] + ["javascript", "screenshot", "disposed", "browsersClosed"]
    sample, = result["samples"]
    require(sample["Events"] == events and sample["OpenBrowsersAfterClose"] == 0, "Unexpected browser events")
    require(result["helperPath"] == BASELINE["helperPath"] and any(
        h["role"] == "renderer" and h["parentPid"] == processes["pid"] and h["path"] == result["helperPath"]
        for h in processes["observedHelpers"]), "Wrong helper or no renderer")
    manifest = read(root / "deployment.json")
    inputs = INPUTS.copy()
    if manifest.get("rid", BASELINE["rid"]) != BASELINE["rid"]:
        inputs["OfficialFixture/plugins/FrozenPlugin.dll"] = sha(root / "plugin/FrozenPlugin.dll")
        project = PROJECTS[control]
        inputs[f"{project}/packages.lock.json"] = sha(root / "source" / project / "packages.lock.json")
    require(manifest["control"] == control and manifest["sourceSha256"] == inputs, "Changed fixture")
    modules = {name.lower() for name in result["modules"]}
    allowed = {name.lower() for name in manifest["files"]} | {"plugins/frozenplugin.dll"}
    allowed.update(PROJECTS[control].lower() + suffix for suffix in (".dll", ".exe"))
    require(modules <= allowed and {"libcef.dll", "cefsharp.core.runtime.dll", "ijwhost.dll",
                                  "plugins/frozenplugin.dll"} <= modules, "Unexpected loaded module")
    baseline = read(FIXTURES.parents[1] / "contracts" / VERSIONS["contractProfile"] / "official-win-x64.json")
    for key in ("cef", "javascript", "plugin", "runtime"):
        require(result[key] == baseline[key], f"Unexpected {key}")
    require(result["runtime"] == BASELINE["runtime"] and result["shutdown"] and
            result["exitCode"] == processes["exitCode"] == 0 and not processes["remainingHelpers"] and
            not processes["forcedCleanup"], "Wrong runtime or shutdown")
    require(result["screenshot"]["rgb"] == "2d71b5", "Wrong screenshot pixel")
    return {k: result[k] for k in ("cef", "plugin", "javascript", "screenshot", "helperPath", "defaults",
                                  "runtime", "assemblies", "modules")} | {"events": events}


def compare(first, second):
    for control in PROJECTS:
        left, right = first / control, second / control
        require(left.resolve() != right.resolve(), "Expected separate runs")
        require(read(left / "environment.json")["commit"] == read(right / "environment.json")["commit"],
                "Mixed commits")
        require(read(left / "deployment.json") == read(right / "deployment.json"), f"{control} deployment drift")
        require(smoke(left, control) == smoke(right, control), f"{control} behavior drift")
    print("Verified all three independent official deployments and browser results.")


if __name__ == "__main__":
    mode, root, arg, *options = sys.argv[1:]
    if mode == "compare":
        compare(Path(root), Path(arg))
    else:
        if mode == "deployment":
            deployment(Path(root), arg, *options)
        else:
            smoke(Path(root), arg)
