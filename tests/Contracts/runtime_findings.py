"""Keep binding, declaration and implementation gaps in separate units."""
import json
from pathlib import Path
import re
import sys

from member_inventory import read, require


PRIMARY = {"IFrame": "RuntimeFrame", "IBrowser": "RuntimeBrowser", "IRequestContext": "RequestContext",
           "IBrowserHost": "RuntimeBrowserHost", "IWindowInfo": "WindowInfo"}


def declarations(profile):
    runtime = next(a for a in read(profile / "api.json")["assemblies"]
                   if a["asset"]["role"] == "reference" and a["asset"]["path"].endswith("Core.Runtime.dll"))
    official = {f"{t['name']}::{m['name']} {m['flags'].split(',')[0]} {m['signature']['display']}"
                for t in runtime["types"] for m in t["methods"] if m["visible"]}
    replacement = set((profile / "CefSharp.Core.Runtime.txt").read_text().splitlines())
    return sorted(official - replacement)


def findings(profile, run):
    inventory = read(run / "member-inventory.json")
    report = read(run / "runtime-binding.json")
    missing = [dict(caller=c["assembly"], token=r["token"], signature=r["signature"], impact=r["impact"])
               for c in report["production"]["references"] for r in c["references"] if not r["target"]]
    require(len(missing) == report["productionUnresolvedReferences"], "Missing binding diagnostics")
    index = {(x["type"], x["name"], x["signature"]): x for x in read(run / "member-links.json")
             if x.get("behavior") == "System.NotSupportedException"
             and x["implementation"].split("/")[1].split("::")[0] ==
             "CefSharp.Core." + PRIMARY.get(x["type"].split(".")[-1], "")}
    direct = []
    candidates = []
    sources = Path(__file__).resolve().parents[2] / "src/CefSharp.Runtime"
    code = "\n".join(p.read_text(encoding="utf-8-sig") for p in sorted(sources.glob("*.cs")))
    for item in inventory["members"]:
        if "interface" not in item:
            continue
        owner, name = item["name"].split("::")
        key = owner, name, item["signature"]
        if key in index:
            direct.append(item["token"] + " " + item["name"] + " " + item["signature"])
        if owner == "CefSharp.IBrowserSettings" and item["kind"] == "property" and not re.search(
                rf"\bbrowserSettings\.{name}\b", code):
            candidates.append(dict(member=item["name"], reason="no browserSettings read in Runtime"))
        if name.endswith("Handler") and item["kind"] == "property" and not re.search(rf"\.{name}\b", code):
            candidates.append(dict(member=item["name"], reason="no Runtime handler access"))
    for path in sorted(sources.glob("*.cs")):
        for line in path.read_text(encoding="utf-8-sig").splitlines():
            if re.search(r"\)\s*(?:\{\s*\}|=>\s*(?:false|0|null|default);)$", line) and ": this(" not in line:
                candidates.append(dict(source=path.name, declaration=line.strip(), reason="empty or constant body"))
    require(len(direct) == len(index), "Unmapped direct exception")
    return dict(commit=report["commit"], rid=report["rid"], unresolved=missing,
                unmatched=declarations(profile), direct=sorted(direct), candidates=candidates,
                otherBodies=[x for x in read(run / "member-links.json") if x.get("behavior")
                             and x not in index.values()])


def check(result, expected):
    for group in ("direct", "unmatched"):
        added = set(result[group]) - set(expected[group])
        stale = set(expected[group]) - set(result[group])
        require(not added and not stale, f"{group}: new {added}, stale {stale}")


if __name__ == "__main__":
    profile, run = map(Path, sys.argv[1:])
    result = findings(profile, run)
    (run / "runtime-findings.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    check(result, read(profile / "runtime-method-gaps.json"))
    print({k: len(result[k]) for k in ("unresolved", "direct", "unmatched", "candidates")})
