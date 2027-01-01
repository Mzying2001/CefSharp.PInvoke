"""Restore a RID-free library through two TFMs and switch the executable RID."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile


def check(feed, version, report):
    selected = {}
    with tempfile.TemporaryDirectory() as temporary:
        root = Path(temporary)
        library = root / "Library"
        library.mkdir()
        project = library / "Library.csproj"
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageReference Include="CefSharp.PInvoke.OffScreen" Version="[{version}]" /></ItemGroup>
</Project>""")
        (library / "Library.cs").write_text("public class Library { public static System.Type Control => "
                                            "typeof(CefSharp.OffScreen.ChromiumWebBrowser); }")
        config = root / "NuGet.Config"
        config.write_text("<configuration><packageSources><clear /></packageSources></configuration>")
        options = ["--source", feed, "--packages", root / "cache", "--configfile", config]
        subprocess.run(["dotnet", "restore", project, *options], check=True)
        subprocess.run(["dotnet", "build", project, "--no-restore"], check=True)
        app = root / "App"
        app.mkdir()
        project = app / "App.csproj"
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$(AppTfm)</TargetFramework>
    <OutputType>Exe</OutputType>
    <UseAppHost>false</UseAppHost>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Library/Library.csproj" />
    <PackageReference Include="CefSharp.PInvoke.Native.$(RuntimeIdentifier)" Version="[{version}]" />
  </ItemGroup>
</Project>""")
        (app / "Program.cs").write_text("System.Console.WriteLine(Library.Control);")
        rids = json.loads((feed.parent / "package-contract.json").read_text())["rids"]
        cases = [("net8.0", rid) for rid in rids]
        cases.extend(("net8.0-windows", rid) for rid in rids if rid.startswith("win-"))
        for tfm, rid in cases:
            subprocess.run(["dotnet", "restore", project, *options, f"-p:AppTfm={tfm}",
                            f"-p:RuntimeIdentifier={rid}"], check=True)
            assets = json.loads((app / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
            group = "net8.0" if tfm == "net8.0" else "net8.0-windows7.0"
            target = assets["targets"][f"{group}/{rid}"]
            control = target[f"CefSharp.PInvoke.OffScreen/{version}"]
            for field, folder in (("compile", "ref"), ("runtime", "lib")):
                expected = {f"{folder}/{group}/CefSharp.OffScreen.dll"}
                if set(control[field]) != expected:
                    raise ValueError(f"Wrong {field} assets on {tfm}/{rid}: {control[field]}")
            native = [name for name in target if name.startswith("CefSharp.PInvoke.Native.")]
            runtime = target[f"CefSharp.PInvoke.Runtime/{version}"]["runtime"]
            if (native != [f"CefSharp.PInvoke.Native.{rid}/{version}"] or
                    f"runtimes/{rid}/lib/net8.0/CefSharp.Core.Runtime.dll" not in runtime):
                raise ValueError(f"Wrong RID after restore: {native}, {runtime}")
            selected[f"{tfm}/{rid}"] = dict(native=native, control=control, runtime=runtime)
    report.write_text(json.dumps(selected, indent=2) + "\n")


if __name__ == "__main__":
    check(Path(sys.argv[1]).resolve(), sys.argv[2], Path(sys.argv[3]))
