"""Run the pinned MonkeySharp Demo against the official, replacement and restored providers."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[2]
LOCK = json.loads((ROOT / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
CONSUMER = LOCK["consumer"]


def verify_source(repository):
    git = ["git", "-C", repository]
    tree = subprocess.check_output(git + ["rev-parse", CONSUMER["commit"] + "^{tree}"], text=True).strip()
    listing = subprocess.check_output(git + ["ls-tree", "-rz", CONSUMER["commit"]])
    if tree != CONSUMER["tree"] or hashlib.sha256(listing).hexdigest() != CONSUMER["treeListingSha256"]:
        raise ValueError("Unexpected MonkeySharp source tree")
    print(f"Verified {CONSUMER['commit']} tree {tree}")


def run(repository, feed, output):
    output.mkdir(parents=True)
    snapshot = output / "source.zip"
    subprocess.run(["git", "-C", repository, "archive", "--format=zip", "-o", snapshot, CONSUMER["commit"]], check=True)
    package, = feed.glob("CefSharp.PInvoke.Wpf.*.nupkg")
    version = package.name.removeprefix("CefSharp.PInvoke.Wpf.").removesuffix(".nupkg")
    report = dict(commit=subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip(),
                  consumerCommit=CONSUMER["commit"], packageVersion=version, phases={})
    version_property = f"-p:CefSharpVersion={LOCK['officialVersion']}"
    for phase in ("official", "replacement", "restored"):
        directory = output / phase
        print(f"Testing {phase} in {directory}", flush=True)
        with ZipFile(snapshot) as archive:
            archive.extractall(directory)
            inputs = {name: hashlib.sha256(archive.read(name)).hexdigest() for name in archive.namelist()
                      if name.endswith((".cs", ".js", ".xaml", ".config", ".resx"))}
        demo = directory / CONSUMER["project"]
        if phase == "replacement":
            for project in (demo, directory / "Mzying2001.MonkeySharp.CefSharp/Mzying2001.MonkeySharp.CefSharp.csproj"):
                original = project.read_bytes()
                changed, count = re.subn(rb'Include="CefSharp\.(Common|Wpf)" Version="[^"]+"',
                                         rb'Include="CefSharp.PInvoke.\1" Version="[' + version.encode() + rb']"', original)
                if count != (2 if project == demo else 1):
                    raise ValueError(f"Unexpected references in {project}")
                project.write_bytes(changed)
        publish = directory / "publish"
        build = ["dotnet", "publish", demo, version_property, "-c", "Release", "-p:Platform=x64", "-r", "win-x64",
                 "--self-contained", "false", "-p:NuGetAudit=false", "-o", publish, "-v:q"]
        if phase == "replacement":
            cache = directory / "packages"
            subprocess.run(["dotnet", "restore", demo, version_property, "-p:Platform=x64", "-r", "win-x64", "-p:NuGetAudit=false",
                            "-p:SelfContained=false", "--configfile", feed.parent / "NuGet.Config",
                            f"-p:RestoreAdditionalProjectSources={Path.home() / '.nuget/packages'}", "--packages", cache], check=True)
            build += ["--no-restore", f"-p:RestorePackagesPath={cache}"]
        subprocess.run(build, check=True)
        assets = json.loads((demo.parent / "obj/project.assets.json").read_text())
        graph = sorted(assets["libraries"])
        if any(k.startswith("CefSharp.PInvoke.") for k in graph) != (phase == "replacement"):
            raise ValueError("Unexpected restore graph")
        for path, sha in inputs.items():
            if hashlib.sha256((directory / path).read_bytes()).hexdigest() != sha:
                raise ValueError(f"Changed consumer source {path}")
        runtime = publish / "CefSharp.Core.Runtime.dll"
        digest = hashlib.sha256(runtime.read_bytes()).hexdigest()
        if phase == "replacement":
            contract = json.loads((feed.parent / "package-contract.json").read_text())
            if digest != contract["assemblies"][runtime.name] or contract["packageVersion"] != version:
                raise ValueError("Incorrect production Runtime")
        else:
            common = next(item for item in LOCK["packages"] if item["id"] == "CefSharp.Common.NETCore")
            if digest != common["winX64Assets"]["runtimes/win-x64/lib/net6.0/CefSharp.Core.Runtime.dll"]:
                raise ValueError("Incorrect official Runtime")
        evidence = directory / "smoke.json"
        with (directory / "browser.log").open("w") as log:
            process = subprocess.Popen([publish / "MonkeySharpDemo.exe", "--smoke", "--smoke-case", "all",
                                        "--smoke-report", evidence, "--smoke-profile", directory / "profile"],
                                       cwd=publish, stdout=log, stderr=subprocess.STDOUT)
            try:
                code = process.wait(timeout=180)
            except subprocess.TimeoutExpired:
                with (directory / "timeout-tree.txt").open("w") as tree:
                    subprocess.run(["tasklist", "/FO", "CSV", "/FI", "IMAGENAME eq MonkeySharpDemo.exe"], stdout=tree)
                subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"], check=False)
                raise
        result = json.loads(evidence.read_text(encoding="utf-8-sig")) if evidence.exists() else {}
        checks = result.get("checks", {})
        environment = result.get("environment", {})
        passed = (environment.get("cefSharpVersion") == LOCK["officialVersion"] + ".0" and
                  environment.get("platform") == "x64" and code == 0 and result.get("success") and result.get("smokeCase") == "all" and
                  checks.get("finalDisposal") and all(value is True for value in checks.values()))
        report["phases"][phase] = dict(exitCode=code, checks=checks, passed=bool(passed), restoreGraph=graph,
                                       runtimeSha256=digest, environment=environment,
                                       sourceSha256=inputs)
        (output / "business.json").write_text(json.dumps(report, indent=2) + "\n")
    phases = list(report["phases"].values())
    if (not all(p["passed"] and p["checks"] == phases[0]["checks"] for p in phases) or
            phases[0]["restoreGraph"] != phases[-1]["restoreGraph"]):
        raise ValueError(f"Business comparison failed in {output}")
    print(f"Verified official, replacement and restored providers across {len(phases[0]['checks'])} checks.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository", type=Path)
    parser.add_argument("--source-only", action="store_true")
    for name in ("feed", "output"):
        parser.add_argument(name, type=Path, nargs="?")
    args = parser.parse_args()
    verify_source(args.repository.resolve())
    if not args.source_only:
        if not args.feed or not args.output:
            parser.error("Provide feed and output or specify --source-only")
        run(args.repository.resolve(), args.feed.resolve(), args.output.resolve())
