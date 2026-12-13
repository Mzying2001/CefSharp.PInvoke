"""Check the selected .NETCore graph, deployed bytes and reproducible desktop observations."""
import json
from pathlib import Path
import sys

from verify_report import BASELINE, INPUTS, LOCKED, PROJECTS, VERSIONS, check_hash, read, require, sha


def deployment(root, control):
    project = PROJECTS[control]
    source = root / "source"
    publish = root / "deployment"
    for name, digest in INPUTS.items():
        check_hash(source / name, digest)
    assets = read(source / project / "obj/project.assets.json")
    target = assets["targets"][BASELINE["restoreTarget"]]
    deps = read(publish / (project + ".deps.json"))
    runtime = deps["targets"][deps["runtimeTarget"]["name"]]
    common = "CefSharp.Common.NETCore"
    entry = f"CefSharp.{control}.NETCore"
    direct = {entry, common} if control == "Wpf" else {entry}
    framework = assets["project"]["frameworks"]["net8.0-windows7.0"]
    require(set(framework["dependencies"]) == direct, "Unexpected direct packages")
    ids = (common, entry, "chromiumembeddedframework.runtime", "chromiumembeddedframework.runtime.win-x64")
    expected = {f"{key}/{LOCKED[key]['version']}" for key in ids}
    require(set(target) == expected and set(runtime) == expected | {project + "/1.0.0"}, "Unexpected dependency graph")
    files = {}
    for key in ids:
        package = LOCKED[key]
        identity = key + "/" + package["version"]
        members = package["winX64Assets"]
        compile_files = {name for name in members if name.startswith("ref/")}
        require(set(target[identity].get("compile", {})) == compile_files, f"Unexpected ref for {identity}")
        for kind in ("runtime", "native"):
            selected = set(target[identity].get(kind, {}))
            require(selected == set(runtime[identity].get(kind, {})), f"Unexpected {kind} for {key}")
            require(selected <= members.keys(), f"Unlocked {kind} for {key}")
        for member, digest in members.items():
            if member.startswith("ref/") or member.endswith(".xml"):
                continue
            name = member.removeprefix("CEF/win-x64/") if member.startswith("CEF/") else Path(member).name
            if member.endswith(".dll") and "/native/" not in member:
                require(member in runtime[identity]["runtime"], f"Missing runtime selection for {name}")
            check_hash(publish / name, digest)
            if name in files:
                require(files[name]["sha256"] == digest, f"Conflicting asset {name}")
                continue
            files[name] = dict(package=key, version=package["version"], source=member, sha256=digest)
    check_hash(publish / "plugins/FrozenPlugin.dll", INPUTS["OfficialFixture/plugins/FrozenPlugin.dll"])
    check_hash(publish / "Fixture.html", INPUTS["OfficialFixture/Fixture.html"])
    require({p.name for p in publish.rglob("*.dll")} == {n for n in files if n.endswith(".dll")} |
            {project + ".dll", "FrozenPlugin.dll"}, "Unexpected assembly set")
    result = dict(control=control, sourceSha256=INPUTS, restoreGraph=target, files=files,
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
    require(result["samples"][0]["Events"] == events, "Unexpected browser events")
    require(result["runtime"] == BASELINE["runtime"] and result["shutdown"] and
            result["exitCode"] == processes["exitCode"] == 0 and not processes["remainingHelpers"] and
            not processes["forcedCleanup"], "Wrong runtime or shutdown")
    require(result["screenshot"]["rgb"] == "2d71b5" and
            result["cef"]["CefSharpVersion"] == VERSIONS["officialVersion"] + ".0", "Wrong pixel or version")
    return {k: result[k] for k in ("cef", "plugin", "javascript", "screenshot", "helperPath", "defaults",
                                  "runtime", "assemblies", "modules")} | {"events": events}


def compare(first, second):
    for control in PROJECTS:
        left, right = first / control, second / control
        require(left.resolve() != right.resolve(), "Expected separate runs")
        require(read(left / "deployment.json") == read(right / "deployment.json"), f"{control} deployment drift")
        require(smoke(left, control) == smoke(right, control), f"{control} behavior drift")
    print("Verified all three independent official deployments and browser results.")


if __name__ == "__main__":
    mode, root, arg = sys.argv[1:]
    if mode == "compare":
        compare(Path(root), Path(arg))
    else:
        {"deployment": deployment, "smoke": smoke}[mode](Path(root), arg)
