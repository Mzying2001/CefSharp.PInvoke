"""Check frozen Windows consumers, their installed packages and real browser observations."""

import difflib
import hashlib
import json
import sys
from pathlib import Path

FIXTURES = Path(__file__).resolve().parent
sys.path.insert(0, str(FIXTURES.parent / "Packaging"))
from launcher import verify_launcher
PROJECTS = {"Wpf": "OfficialFixture", "WinForms": "WinFormsFixture", "OffScreen": "OffScreenFixture"}
PHASES = ("official", "replacement", "restored")
RUNTIME = "CefSharp.Core.Runtime.dll"
RID = "win-x64"
NATIVE = "chromiumembeddedframework.runtime." + RID
REPLACEMENT = "CefSharp.PInvoke."
PLUGIN = "plugins/FrozenPlugin.dll"


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


VERSIONS = read(FIXTURES.parents[1] / "eng/pinvoke/versions.lock.json")
LOCKED = {item["id"]: item for item in VERSIONS["packages"] + VERSIONS["fixturePackages"]}
BASELINE = read(FIXTURES / "fixture.lock.json")
INPUTS = BASELINE["files"] | read(FIXTURES / "hosts.lock.json")["files"]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha(path):
    if sys.platform == "win32" and len(str(path.absolute())) >= 260:
        path = Path("\\\\?\\" + str(path.absolute()))
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def check_hash(path, expected):
    actual = sha(path)
    require(actual == expected, f"{path}: expected SHA256 {expected}, got {actual}")
    return actual


def reference_diff(name, original, current, control, version):
    """Reverse only the exact allowed XML edits and compare all other bytes."""
    restored = current
    tag = "PackageVersion" if name.endswith(".props") else "PackageReference"
    for package in (("Common", "Wpf") if control == "Wpf" else (control,)):
        def reference(prefix, number):
            attr = "" if control == "OffScreen" and tag == "PackageReference" else f' Version="[{number}]"'
            suffix = ".NETCore" if prefix == "CefSharp." else ""
            return f'<{tag} Include="{prefix}{package}{suffix}"{attr} />'.encode()

        updated = reference(REPLACEMENT, version)
        require(restored.count(updated) == 1, f"{name}: missing or duplicate {package} reference")
        restored = restored.replace(updated, reference("CefSharp.", VERSIONS["officialVersion"]))
    attr = "" if control == "OffScreen" and tag == "PackageReference" else f' Version="[{version}]"'
    native = f'<{tag} Include="{REPLACEMENT}Native.{RID}"{attr} />'.encode()
    require(restored.count(native) == 1, f"{name}: missing or duplicate Native reference")
    restored = restored.replace(native, b"")
    require(restored == original, f"{name}: edit outside approved package references")
    return "".join(difflib.unified_diff(original.decode().splitlines(True), current.decode().splitlines(True),
                                        f"official/{name}", f"replacement/{name}"))


def check_sources(stage, control, version):
    source = stage / "source"
    project = PROJECTS[control]
    replacement = stage.name == "replacement"
    shared = {"OfficialFixture/Fixture.html", f"OfficialFixture/{PLUGIN}", "BrowserChecks.cs"}
    expected = {name for name in INPUTS if name.startswith(project + "/")} | shared
    actual = {p.relative_to(source).as_posix() for p in source.rglob("*")
              if p.is_file() and not {"obj", "bin"}.intersection(p.relative_to(source).parts)}
    require(actual == expected, f"Unexpected source set: {actual ^ expected}")
    hashes, changes = {}, {}
    for name in sorted(expected):
        path = source / name
        original = FIXTURES / name
        check_hash(original, INPUTS[name])
        if replacement and path.suffix in (".csproj", ".props"):
            changes[name] = reference_diff(name, original.read_bytes(), path.read_bytes(), control, version)
        elif name == f"OfficialFixture/{PLUGIN}" and RID != "win-x64":
            check_hash(path, sha(stage.parents[1] / "plugin/FrozenPlugin.dll"))
        elif not ((replacement or RID != "win-x64") and path.name == "packages.lock.json"):
            check_hash(path, INPUTS[name])
        hashes[name] = sha(path)
    result = {"sourceSha256": hashes, "projectDiff": changes}
    if control == "Wpf":
        baml, = (source / project / "obj").rglob("BrowserWindow.baml")
        require(baml.stat().st_size > 0, "Empty WPF BAML")
        result["bamlSha256"] = sha(baml)
    return result


def check_graph(stage, control, version):
    assets = read(stage / "source" / PROJECTS[control] / "obj/project.assets.json")
    target, = (value for key, value in assets["targets"].items() if key.endswith("/" + RID))
    replacement = stage.name == "replacement"
    prefix = REPLACEMENT if replacement else "CefSharp."
    suffix = "" if replacement else ".NETCore"
    direct = {prefix + control + suffix}
    if control == "Wpf":
        direct.add(prefix + "Common" + suffix)
    if replacement:
        direct.add(REPLACEMENT + "Native." + RID)
    require(set(assets["project"]["frameworks"]["net8.0-windows7.0"]["dependencies"]) == direct, "Unexpected direct references")
    expected = {prefix + control + suffix, prefix + "Common" + suffix}
    if replacement:
        expected.update((REPLACEMENT + "Runtime", REPLACEMENT + "Native." + RID))
    else:
        expected.update(("chromiumembeddedframework.runtime", NATIVE))
    packages = {name: version if name.startswith(REPLACEMENT) else LOCKED[name]["version"] for name in expected}
    keys = {f"{name}/{number}" for name, number in packages.items()}
    require(set(assets["libraries"]) == keys == set(target), f"Unexpected restore graph for {stage}")
    require(Path(assets["project"]["restore"]["packagesPath"]) == stage / "packages", "Shared package cache")
    lock = read(stage / "source" / PROJECTS[control] / "packages.lock.json")
    for group in lock["dependencies"].values():
        for package, entry in group.items():
            require(packages.get(package) == entry["resolved"], f"Unexpected lock version for {package}")
            library = assets["libraries"][f"{package}/{entry['resolved']}"]
            require(library["sha512"] == entry["contentHash"], f"Unexpected lock hash for {package}")
    if replacement:
        selected = target[f"{REPLACEMENT}Runtime/{version}"]["runtime"]
        require(f"runtimes/{RID}/lib/net8.0/{RUNTIME}" in selected, "Wrong Runtime selected")
    return packages


def deployment(stage, control, version):
    packages = check_graph(stage, control, version)
    project = PROJECTS[control]
    replacement = stage.name == "replacement"
    prefix = REPLACEMENT if replacement else "CefSharp."
    folder = "managed/" if replacement else ""
    native = "subprocess/" if replacement else ""
    helper = project + ".exe" if replacement else native + "CefSharp.BrowserSubprocess.exe"
    publish = stage / "publish"
    if replacement:
        manifest = read(stage.parents[1] / "switch-report.json")["packages"]
        for package, number in packages.items():
            archive = f"{package}.{number}.nupkg"
            check_hash(stage / "packages" / package.lower() / number / archive.lower(), manifest[archive])
        deps = read(publish / folder / (project + ".deps.json"))
        graph = deps["targets"][deps["runtimeTarget"]["name"]]
        require({key for key in graph if not key.startswith(project + "/")} ==
                {f"{key}/{value}" for key, value in packages.items()}, "Unexpected deployment dependency graph")
    files = {}

    def record(name, origin, expected):
        files[name] = {"source": origin, "sha256": check_hash(publish / name, expected)}

    def asset(name, package, member, expected=None):
        number = packages[package]
        cached = stage / "packages" / package.lower() / number / member
        digest = sha(cached)
        if expected:
            require(digest == expected, f"Wrong package asset {package}/{member}")
        record(name, f"{package}/{number}/{member}", digest)

    for component in ("Common", control):
        key = f"CefSharp.{component}.NETCore"
        for member, digest in (LOCKED[key]["sharedAssets"] | LOCKED[key]["ridAssets"].get(RID, {})).items():
            if member.startswith("ref/") or member.endswith(".xml"):
                continue
            name = Path(member).name
            if not replacement:
                asset(name, key, member, digest)
            elif name in ("CefSharp.dll", "CefSharp.Core.dll", f"CefSharp.{control}.dll"):
                asset(folder + name, prefix + component, member.replace("net6.0", "net8.0"), digest)
    if replacement:
        asset(folder + "CefSharp.BrowserSubprocess.Core.dll", REPLACEMENT + "Native." + RID,
              f"tools/{RID}/selfhost/CefSharp.BrowserSubprocess.Core.dll")
        for dll in (RUNTIME, "Backend.Cef.dll", "Backend.Cef.Interop.dll", "Backend.Ipc.dll", "Backend.Platform.dll", "Backend.Renderer.dll"):
            asset(folder + dll, REPLACEMENT + "Runtime", f"runtimes/{RID}/lib/net8.0/" + dll)
        for filename in ("Backend.Cef.dll", "Backend.Cef.Interop.dll", "Backend.Ipc.dll", "Backend.Platform.dll",
                         "Backend.Renderer.dll", "Backend.Subprocess.dll", "Backend.Subprocess.exe",
                         "Backend.Subprocess.runtimeconfig.json", "Backend.Subprocess.deps.json", "CEF-LICENSE.txt",
                         "CEF-CREDITS.html", "CefSharp-LICENSE.txt"):
            asset(native + filename, REPLACEMENT + "Native." + RID, f"tools/{RID}/subprocess/" + filename)

    for member, digest in (LOCKED[NATIVE]["sharedAssets"] | LOCKED[NATIVE]["ridAssets"].get(RID, {})).items():
        filename = member.removeprefix(f"runtimes/{RID}/native/").removeprefix(f"CEF/{RID}/")
        if replacement:
            asset(native + filename, REPLACEMENT + "Native." + RID, f"tools/{RID}/subprocess/" + filename, digest)
        else:
            asset(native + filename, NATIVE, member, digest)

    for name in (PLUGIN, "Fixture.html"):
        expected = INPUTS["OfficialFixture/" + name]
        if name == PLUGIN and RID != "win-x64":
            expected = sha(stage.parents[1] / "plugin/FrozenPlugin.dll")
        record(name, "OfficialFixture/" + name, expected)
    if replacement:
        package = REPLACEMENT + "Native." + RID
        origin = f"{package}/{packages[package]}/tools/{RID}/bootstrap/bootstrap.exe"
        template = stage / "packages" / origin.lower()
        exe = publish / (project + ".exe")
        digest = verify_launcher(template, exe, publish / folder / (project + ".dll"))
        files[exe.name] = {"source": origin, "templateSha256": digest, "sha256": sha(exe)}
        for name, member in ((project + ".dll", "bootstrap/Bootstrap.dll"),
                             ("chrome_elf.dll", "subprocess/chrome_elf.dll")):
            asset(name, REPLACEMENT + "Native." + RID, f"tools/{RID}/" + member)
        sidecar = publish / (project + ".exe.cef")
        require(sidecar.read_text(encoding="utf-8-sig").strip().replace("\\", "/") == "subprocess",
                "Wrong sandbox deployment directory")
        record(project + ".exe.cef", project + ".csproj", sha(sidecar))
    for suffix in (".dll", ".runtimeconfig.json", ".deps.json") + (() if replacement else (".exe",)):
        name = folder + project + suffix
        record(name, project + ".csproj", sha(publish / name))
    installed = {p.relative_to(publish).as_posix() for p in publish.rglob("*")
                 if p.is_file() and p.suffix.lower() not in (".pdb", ".xml")}
    require(installed == files.keys(), f"Unexpected publish assets: {installed ^ files.keys()}")
    return packages, files, helper, native + "libcef.dll"


def check_run(stage, control, result, version):
    result.update(check_sources(stage, control, version))
    graph, files, helper, library = deployment(stage, control, version)
    result.update(restoreGraph=graph, publishedFiles=files)
    browser, processes = result["browser"], result["processes"]
    require(browser == read(stage / "evidence/browser.json"), "Inconsistent browser evidence")
    require(processes == read(stage / "evidence/processes.json"), "Inconsistent process evidence")
    require(processes["exitCode"] == browser["exitCode"] == 0 and browser["shutdown"] and
            not processes["forcedCleanup"] and not processes["remainingHelpers"], "Unclean shutdown")
    require(browser["helperPath"] == helper and any(
        item["role"] == "renderer" and item["path"] == helper and item["parentPid"] == processes["pid"]
        for item in processes["observedHelpers"]), "Wrong helper or no renderer")
    modules = {name.lower() for name in browser["modules"]}
    require(modules <= {key.lower() for key in files} and
            {m for m in modules if Path(m).name == "libcef.dll"} == {library.lower()}, "Wrong loaded module")
    expected = {item["FullName"].replace("CefSharp.Wpf,", f"CefSharp.{control},"):
                ("managed/" if stage.name == "replacement" else "") + item["path"].replace("CefSharp.Wpf.dll", f"CefSharp.{control}.dll") for item in BASELINE["assemblies"]}
    require({a["FullName"]: a["path"] for a in browser["assemblies"]} == expected, "Wrong loaded assembly identity or location")
    sample, = browser["samples"]
    require(sample["OpenBrowsersAfterClose"] == 0, "Browser leak")
    evidence = stage / "evidence"
    result["screenshotSha256"] = sha(evidence / "screenshot.png")
    result["cefLog"] = f"{control}/{stage.name}/evidence/cef.log"
    result["dumps"] = [p.relative_to(stage).as_posix() for p in evidence.rglob("*.dmp")]
    return {key: browser[key] for key in ("defaults", "cef", "javascript", "screenshot", "plugin")} | {"events": sample["Events"]}


def check_round_trip(official, replacement, restored, phases):
    for key, value in official.items():
        require(value == replacement[key] == restored[key], f"Behavior changed: {key}")
    for field in ("sourceSha256", "restoreGraph", "publishedFiles"):
        before, after = (phases[name][field] for name in ("official", "restored"))
        if field == "publishedFiles":
            # Rebuilding the consumer is allowed. Verify every package file and the frozen plugin.
            before, after = ({k: v for k, v in entries.items() if not v["source"].endswith(".csproj")}
                             for entries in (before, after))
        require(before == after, f"Rollback changed {field}")


def verify(run, report, requested):
    require(set(report["hosts"]) == set(requested), "Missing or unexpected host")
    baseline = read(FIXTURES.parents[1] / "contracts" / VERSIONS["contractProfile"] / "official-win-x64.json")
    report.pop("error", None)
    report["comparisons"] = {}
    for control, phases in report["hosts"].items():
        require(tuple(phases) == PHASES, f"Incomplete switch for {control}")
        results = []
        for phase in PHASES:
            stage = run / control / phase
            print(f"Verifying {control} {phase}", flush=True)
            results.append(check_run(stage, control, phases[phase], report["packageVersion"]))
        check_round_trip(*results, phases)
        for field in ("cef", "javascript", "plugin"):
            require(results[0][field] == baseline[field], f"{control}: changed official baseline {field}")
        report["comparisons"][control] = {"status": "passed", "matched": sorted(results[0]),
                                          "rollback": "passed", "consumer": "rebuilt", "plugin": "frozen" if RID == "win-x64" else "rebuilt-" + RID}


if __name__ == "__main__":
    directory = Path(sys.argv[1]).resolve()
    path = directory / "switch-report.json"
    report = read(path)
    RID = report["rid"]
    require(RID.startswith("win-") and RID in VERSIONS["cef"]["distributions"], "Invalid Switch RID")
    NATIVE = "chromiumembeddedframework.runtime." + RID
    report["status"] = "failed"
    try:
        verify(directory, report, sys.argv[2:] or PROJECTS)
        report["status"] = "passed"
    except Exception as error:
        report["error"] = str(error)
        raise
    finally:
        path.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
