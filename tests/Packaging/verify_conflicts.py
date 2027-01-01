"""Exercise the shipped MSBuild guard through direct and transitive package references."""

import json
from pathlib import Path
import subprocess
import sys
import zipfile


def fixture(feed, name, version, dependency=None, asset=None):
    requirement = ""
    if dependency:
        package, number = dependency
        requirement = f'<dependencies><dependency id="{package}" version="[{number}]" /></dependencies>'
    with zipfile.ZipFile(feed / f"{name}.{version}.nupkg", "w") as archive:
        archive.writestr(f"{name}.nuspec", f"""<package><metadata>
  <id>{name}</id><version>{version}</version><authors>Packaging</authors>
  <description>Local dependency fixture</description>{requirement}
</metadata></package>""")
        if asset:
            archive.writestr(asset, b"Conflicting native asset. Must never be deployed.")


def verify(run, rid, version, upstream):
    windows = rid.startswith("win-")
    project = run / "conflicts"
    project.mkdir(exist_ok=True)
    control = "CefSharp.PInvoke." + ("Wpf" if windows else "OffScreen")
    compatible = "CefSharp.PInvoke.Common" if windows else control
    tfm = "net8.0-windows" if windows else "net8.0"
    native = {"win": "libcef.dll", "linux": "libcef.so", "osx": "Backend.Subprocess"}[rid.split("-")[0]]
    asset = f"runtimes/{rid}/native/{native}"
    fixture(project, "Example.BrowserAssets", "1.0.0", asset=asset)
    fixture(project, "Example.Plugin", "1.0.0", ("Example.BrowserAssets", "1.0.0"))
    fixture(project, "Example.Plugin", "2.0.0", (compatible, version))
    if windows:
        lock = json.loads((Path(__file__).resolve().parents[2] / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
        fixture(project, "Example.OfficialPlugin", "1.0.0", ("CefSharp.Common.NETCore", lock["officialVersion"]))
    config = project / "NuGet.Config"
    config.write_text("<configuration><packageSources><clear /></packageSources>"
                      "<fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>")
    feed = run / "feed"
    if upstream[:1] == ["--feed"]:
        feed, upstream = Path(upstream[1]).resolve(), upstream[2:]
    sources = [feed, project, *sorted({Path(path).resolve().parent for path in upstream})]
    cache = run / ("Wpf/cache" if windows else "consumer-cache")
    reports = []

    def check(name, plugin, number, expected, primary=control, library=False):
        folder = project / name
        folder.mkdir(exist_ok=True)
        consumer = folder / "Consumer.csproj"
        application = windows and not library
        if application:
            (folder / "Program.cs").write_text("return 0;")
        extra = f'<PackageReference Include="{plugin}" Version="[{number}]" />' if plugin else ""
        if application and primary == control:
            extra += f'<PackageReference Include="CefSharp.PInvoke.Native.{rid}" Version="[{version}]" />'
        consumer.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>{tfm}</TargetFramework>
    <OutputType>{"Exe" if application else "Library"}</OutputType>
    <RuntimeIdentifier>{"" if library else rid}</RuntimeIdentifier>
    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
    <CreateHardLinksForAdditionalFilesIfPossible>true</CreateHardLinksForAdditionalFilesIfPossible>
    <CreateHardLinksForPublishFilesIfPossible>true</CreateHardLinksForPublishFilesIfPossible>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="{primary}" Version="[{version}]" />
    {extra}
  </ItemGroup>
</Project>""")
        subprocess.run(["dotnet", "restore", consumer, "--configfile", config, "--packages", cache,
                        *(arg for source in sources for arg in ("--source", source))], check=True)
        for command in ("build", "publish"):
            # Publish must catch the conflict even when compilation is skipped.
            flags = ["--no-build"] if command == "publish" else []
            result = subprocess.run(["dotnet", command, consumer, "--no-restore", "-c", "Release", *flags],
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            output = result.stdout.decode("utf-8", errors="replace")
            (folder / f"{command}.log").write_text(output, encoding="utf-8")
            messages = [line for line in output.splitlines() if "CSPINVOKE001" in line]
            if expected:
                if not result.returncode or not any(all(part in line for part in expected) for line in messages):
                    raise ValueError(f"{name} {command}: missing diagnostic {expected}: {output[-2500:]}")
            elif result.returncode or messages:
                raise ValueError(f"Recomposed dependency failed {command}: {output[-2500:]}")
            scenario = "repaired" if windows and name == "transitive" and number == "2.0.0" else name
            reports.append(dict(scenario=scenario, command=command, exitCode=result.returncode, diagnostics=messages[:4]))

    check("direct", "Example.BrowserAssets", "1.0.0", ["Consumer -> Example.BrowserAssets/1.0.0", asset])
    check("transitive", "Example.Plugin", "1.0.0", ["Example.Plugin/1.0.0 -> Example.BrowserAssets/1.0.0", asset])
    if windows:
        check("official", "Example.OfficialPlugin", "1.0.0",
              ["Example.OfficialPlugin/1.0.0 -> CefSharp.Common.NETCore/", "CefSharp.Core.Runtime.dll"])
        check("official-direct", "CefSharp.Common.NETCore", lock["officialVersion"],
              ["Consumer -> CefSharp.Common.NETCore/", "CefSharp.Core.Runtime.dll"])
        native_error = [f"requires exactly one CefSharp.PInvoke.Native.{rid}/{version}"]
        other = "CefSharp.PInvoke.Native.linux-x64"
        fixture(project, other, version)
        fixture(project, f"CefSharp.PInvoke.Native.{rid}", "1.0.0")
        check("missing-native", "", version, native_error, compatible)
        check("other-native", other, version, native_error, compatible)
        mismatch = "CefSharp.PInvoke.Native." + ("win-x64" if rid != "win-x64" else "win-x86")
        fixture(project, mismatch, version)
        check("wrong-architecture", mismatch, version, native_error, compatible)
        check("multiple-native", other, version, native_error)
        check("wrong-version", f"CefSharp.PInvoke.Native.{rid}", "1.0.0", native_error, compatible)
        check("library", "", version, [], compatible, library=True)
        check("multi-control", "CefSharp.PInvoke.WinForms", version, [])
        check("transitive", "Example.Plugin", "2.0.0", [])
    check("recomposed", "Example.Plugin", "2.0.0", [])
    invalid = [("wrong-rid", "RuntimeIdentifier=linux-musl-arm64", "requires a supported RuntimeIdentifier. Got 'linux-musl-arm64'")]
    if windows:
        other_cpu = "x86" if rid == "win-x64" else "x64"
        invalid.extend([("missing-rid", "RuntimeIdentifier=", "requires a supported RuntimeIdentifier. Got ''"),
                        ("wrong-platform", f"PlatformTarget={other_cpu}", f"PlatformTarget {other_cpu} conflicts with RuntimeIdentifier {rid}")])
    for scenario, prop, message in invalid:
        for command in ("build", "publish"):
            result = subprocess.run(["dotnet", command, project / "recomposed/Consumer.csproj", "--no-restore",
                                     "-c", "Release", f"-p:{prop}"],
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            output = result.stdout.decode("utf-8", errors="replace")
            # The SDK can reject incompatible PlatformTarget before the provider guard runs.
            diagnostic = "NETSDK1032" if scenario == "wrong-platform" and "NETSDK1032" in output else message
            if not result.returncode or diagnostic not in output:
                raise ValueError(f"Missing {scenario} diagnostic on {command}: {output[-1500:]}")
            reports.append(dict(scenario=scenario, command=command, exitCode=result.returncode, diagnostics=[diagnostic]))
    (run / "conflict-report.json").write_text(json.dumps(reports, indent=2) + "\n", encoding="utf-8")
    print(f"Package provider checks passed for {rid}.")


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve(), sys.argv[2], sys.argv[3], sys.argv[4:])
