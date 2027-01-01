"""Compare a committed upstream combination with the current checkout."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import xml.etree.ElementTree as ET

from product_version import product_version

ROOT = Path(__file__).resolve().parents[2]


def snapshot(ref=None):
    def read(path):
        if ref:
            return subprocess.check_output(["git", "show", f"{ref}:{path}"], cwd=ROOT)
        return (ROOT / path).read_bytes()

    def prop(path, name):
        return ET.fromstring(read(path)).findtext(".//" + name)

    lock = json.loads(read("eng/pinvoke/versions.lock.json"))
    if "pinvokeRevision" in lock:
        backend = package = product_version(lock)
    else:
        # Historical commits predate the shared product version.
        backend = prop("src/Backend.Cef/Backend.Cef.csproj", "Version")
        package = prop("packaging/Windows/PackageVersion.props", "CefSharpPInvokePackageVersion")
    cef = lock["cef"]
    profile = "contracts/" + lock["contractProfile"]
    packages = lock["packages"] + lock["fixturePackages"]
    assets = [a["asset"] for a in json.loads(read(profile + "/assembly-refs.json"))["assemblies"]]
    surface = set()
    for assembly in json.loads(read(profile + "/api.json"))["assemblies"]:
        path = assembly["asset"]["path"]
        for t in assembly["types"]:
            if not t["visible"]:
                continue
            owner = path + " " + t["name"]
            surface.add(owner + " " + t["flags"])
            for kind in ("methods", "fields", "properties", "events"):
                for member in t[kind]:
                    if member["visible"]:
                        sig = member.get("signature", {}).get("display", "")
                        surface.add(f'{owner}::{member["name"]} {kind} {member["flags"]} {sig} '
                                    + json.dumps(member.get("defaultValue"), sort_keys=True))
    def digest(path):
        return hashlib.sha256(read(path).replace(b"\r\n", b"\n")).hexdigest()

    contracts = {name: digest(profile + "/" + name) for name in (
        "api.json", "assembly-refs.json", "api-inventory.json", "CefSharp.Core.Runtime.txt",
        "runtime-gaps.json", "verified-members.json")}
    manifest = dict(contracts=contracts, sourceArchive=lock["upstreamSource"]["sha256"],
                    offScreenSources=digest("src/CefSharp.OffScreen/sources.json"),
                    candidateLock=digest("eng/pinvoke/versions.lock.json"),
                    consumerCommit=lock["consumer"]["commit"], officialVersion=lock["officialVersion"],
                    upstreamCommit=lock["upstreamCommit"],
                    officialPackages=[dict(officialPackageId=p["id"], officialPackageVersion=p["version"], sha256=p["sha256"],
                                           assets=(p["sharedAssets"] | p["ridAssets"].get("win-x64", {}))) for p in packages if p["id"].startswith("CefSharp.")],
                    officialAssemblyFullName={a["path"]: a["assemblyFullName"] for a in assets},
                    officialAssetSha256={a["path"]: a["sha256"] for a in assets},
                    nativePackages={p["id"].split(".")[-1]: p for p in packages
                                    if p["id"].startswith("chromiumembeddedframework.runtime.win-")},
                    contractProfile=lock["contractProfile"], helperProtocolVersion=lock["helperProtocolVersion"],
                    backendVersion=backend, packageVersion=package,
                    cefVersion=cef["version"], apiVersion=cef["apiVersion"],
                    distributions=cef["distributions"], bindings=json.loads(read("tools/InteropGen/bindings.sha256.json")),
                    behavior=json.loads(read(profile + "/behavior.json")),
                    lockSha256=hashlib.sha256(json.dumps(lock, sort_keys=True).encode()).hexdigest())
    return manifest, surface


def compare(before, after):
    old, previous = before
    new, current = after
    return dict(before=old, after=new, added=sorted(current - previous), removed=sorted(previous - current),
                changedInputs=sorted(key for key in old.keys() | new.keys() if old.get(key) != new.get(key)),
                behaviorChanged=old["behavior"] != new["behavior"])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline")
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    result = compare(snapshot(args.baseline), snapshot())
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(f'{len(result["added"])} additions, {len(result["removed"])} removals')
