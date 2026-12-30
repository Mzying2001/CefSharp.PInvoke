"""Join reference identities to managed calls, interface maps and candidate scenarios."""
from collections import Counter, defaultdict
import json
from pathlib import Path
import re
import sys


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def require(test, message):
    if not test:
        raise ValueError(message)


def group_for(row, interfaces):
    owner, _, method = row["name"].partition("::")
    short = owner.split(".")[-1]
    if owner in interfaces:
        return "interface"
    if row["asset"].endswith("/CefSharp.Core.Runtime.dll"):
        return "runtime"
    if short == "Cef":
        return "global"
    if method.endswith("Async"):
        return "async"
    if short.endswith("Extensions"):
        return "extensions"
    if short.endswith("Handler"):
        return "handlers"
    if short.endswith("EventArgs"):
        return "event arguments"
    if "Settings" in short:
        return "settings"
    if "CefSharp.DevTools." in owner:
        return "DevTools"
    if "/ref/net6.0-windows" in row["asset"]:
        return "controls"
    if row["kind"] == "field":
        return "fields"
    return "other public types and utilities"


def reference_rows(profile):
    rows = {}
    interfaces = {}
    accessors = {}
    for assembly in read(profile / "api.json")["assemblies"]:
        asset = assembly["asset"]
        if asset["role"] != "reference":
            continue
        path = asset["package"] + "/" + asset["path"]
        require(asset["version"] == profile.name, path)
        for t in assembly["types"]:
            if not t["visible"]:
                continue
            interface = "ClassSemanticsMask" in t["flags"]
            if interface:
                interfaces[t["name"]] = []
            for kind in ("type", "method", "property", "event", "field"):
                for m in [t] if kind == "type" else t["properties" if kind == "property" else kind + "s"]:
                    if not m["visible"]:
                        continue
                    key = path, m["token"]
                    require(key not in rows, key)
                    name = t["name"] if kind == "type" else t["name"] + "::" + m["name"]
                    signature = m.get("signature", {}).get("display") or m.get("type", name)
                    row = dict(asset=path, token=m["token"], name=name, kind=kind, signature=signature,
                               cases=[], implementations=[], callers=[])
                    row["referenceSha256"] = asset["sha256"]
                    if kind == "field":
                        row["defaultValue"] = m["defaultValue"]
                    rows[key] = row
                    if kind in ("event", "property"):
                        row["accessors"] = [m[k] for k in ("getter", "setter", "adder", "remover", "raiser")
                                            if m.get(k)]
                        for token in row["accessors"]:
                            accessors[path, token] = row
                        if kind == "event":
                            row["signature"] = rows[path, m["adder"]]["signature"]
                    if interface and kind in ("method", "property", "event"):
                        interfaces[t["name"]].append(row)
    entries = read(profile / "api-inventory.json")["entries"]
    seen = set()
    for entry in entries:
        key = entry["package"] + "/" + entry["path"], entry["token"]
        require(key not in seen and rows[key]["name"] == entry["name"], key)
        seen.add(key)
        rows[key]["category"] = entry["category"]
    require(len(seen) == len(rows) == 19160, (len(seen), len(rows)))
    totals = Counter()
    for name, group in interfaces.items():
        group[:] = [r for r in group if (r["asset"], r["token"]) not in accessors]
        for row in group:
            totals[row["kind"]] += 1
            row["interface"] = name
    require(len(interfaces) == 102 and totals == dict(method=427, property=237, event=18), totals)
    for key, row in rows.items():
        if key in accessors:
            row["accessorOf"] = accessors[key]["token"]
        row["group"] = group_for(row, interfaces)
    return rows, interfaces


def inventory(profile, coverage, links):
    rows, interfaces = reference_rows(profile)
    by_signature = defaultdict(list)
    for row in rows.values():
        if row["kind"] == "method":
            by_signature[row["name"], row["signature"]].append(row)
    unmatched = []
    for link in links:
        owner = re.sub(r"^\[[^]]+\]", "", link["type"])
        signature = link["signature"].replace(link["type"].removesuffix(owner), "")
        candidates = by_signature[owner + "::" + link["name"], signature]
        # The .NET 6 reference facade forwards this collection to System.Security.Cryptography on .NET 8.
        if not candidates and owner == "CefSharp.IRequestHandler" and link["name"] == "OnSelectClientCertificate":
            signature = signature.replace("[System.Security.Cryptography]System.Security.Cryptography.X509Certificates.X509Certificate2Collection",
                                          "[System.Security.Cryptography.X509Certificates]System.Security.Cryptography.X509Certificates.X509Certificate2Collection")
            candidates = by_signature[owner + "::" + link["name"], signature]
        if len(candidates) != 1:
            unmatched.append(dict(link, matches=len(candidates)))
            continue
        row = candidates[0]
        field, value = ("callers", link["caller"]) if "caller" in link else ("implementations", link["implementation"])
        for target in (row, rows.get((row["asset"], row.get("accessorOf")))):
            if target and value not in target[field]:
                target[field].append(value)
    for scope, count in (("windows", 84), ("portable", 26)):
        members = coverage[scope]["members"]
        require(len(members) == count, scope)
        for m in members:
            if m.get("extension") and m["member"] == "OffScreenHost.Run":
                continue
            row = rows[m["asset"], m["token"]]
            require(row["name"] == m["name"] and m["evidence"] and
                    not any(c["scope"] == scope for c in row["cases"]), m)
            row["cases"].append(dict(scope=scope, evidence=m["evidence"]))
    return dict(version=profile.name, interfaces={n: len(g) for n, g in interfaces.items()},
                members=list(rows.values()), unmatchedLinks=unmatched,
                unassigned=[r["name"] for r in rows.values() if "interface" in r and not r["cases"]])


if __name__ == "__main__":
    profile, run = map(Path, sys.argv[1:])
    result = inventory(profile, read(run / "api-coverage.json"), read(run / "member-links.json"))
    (run / "member-inventory.json").write_text(json.dumps(result, ensure_ascii=False), encoding="utf-8")
