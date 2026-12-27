"""Compare generated DevTools declarations and link only observed protocol calls."""
from collections import Counter, defaultdict

from member_inventory import read, require


OBSERVED = {
    "Page": ("EnableAsync", "GetFrameTreeAsync", "FrameAttached", "DisableAsync"),
    "Network": ("EnableAsync", "RequestWillBeSent", "DisableAsync"),
    "DOM": ("EnableAsync", "GetDocumentAsync", "QuerySelectorAsync", "SetAttributeValueAsync",
            "AttributeModified", "DisableAsync"),
    "Target": ("SetDiscoverTargetsAsync", "TargetCreated", "GetTargetsAsync"),
    "Runtime": ("EvaluateAsync", "EnableAsync", "ConsoleAPICalled", "DisableAsync"),
}


def declarations(assembly):
    for t in assembly["types"]:
        if not t["visible"] or not t["name"].startswith("CefSharp.DevTools."):
            continue
        methods = {m["token"]: m["signature"]["display"] for m in t["methods"]}
        yield t["token"], (t["name"], "type", t["flags"])
        for kind, key in (("method", "methods"), ("property", "properties"), ("field", "fields"), ("event", "events")):
            for member in t[key]:
                if member["visible"]:
                    # Event TypeSpec tokens are local to each assembly. Compare decoded delegate signatures.
                    signature = methods[member["adder"]] if kind == "event" else member["signature"]["display"]
                    yield member["token"], (t["name"] + "::" + member["name"], kind, signature)


def compare_domains(profile, report, public=None):
    core = [a for a in read(profile / "api.json")["assemblies"] if a["asset"]["path"].endswith("/CefSharp.Core.dll")]
    reference, = (a for a in core if a["asset"]["role"] == "reference")
    implementation, = (a for a in core if a["asset"]["role"] == "implementation")
    entries = dict(declarations(reference))
    require(len(entries) == 13240, "DevTools declaration count changed")
    require(Counter(entries.values()) == Counter(row for _, row in declarations(implementation)),
            "DevTools implementation differs from reference")
    inventory = {row["token"]: (row["name"], row["kind"]) for row in read(profile / "api-inventory.json")["entries"]
                 if row["path"] == reference["asset"]["path"] and row["name"].startswith("CefSharp.DevTools.")}
    require(inventory == {key: value[:2] for key, value in entries.items()}, "Stale DevTools inventory")
    for host, evidence in report["hosts"].items():
        require("devtools.events" in evidence["assertions"], host)
        if "OffScreen" in host:
            require("devtools.domains" in evidence["assertions"], host)
    observed = {f"CefSharp.DevTools.{domain}.{domain}Client::{name}" for domain, names in OBSERVED.items()
                for name in names}
    samples = {}
    if public is not None:
        require(public["commit"] == report["commit"], "Stale public samples")
        samples = {row["token"]: row for row in public["declarations"]
                   if row["asset"].endswith("/CefSharp.Core.dll") and row["name"].startswith("CefSharp.DevTools.")}
        require(samples.keys() == entries.keys(), "Incomplete DevTools sample inventory")
    domains = defaultdict(list)
    for token, (name, kind, signature) in entries.items():
        parts = name.split("::")[0].split(".")
        domain = parts[2] if len(parts) > 3 else "Common"
        tested = name in observed
        item = dict(token=token, name=name, kind=kind, signature=signature,
                    protocol="observed" if tested else "pending")
        if samples:
            entry = samples[token]
            require((entry["name"], entry["kind"]) == (name, kind), (token, name))
            windows = entry["windows"]
            if "serialization" in windows:
                item["serialization"] = windows["serialization"]
            if "sample" in windows:
                item["sample"] = windows["sample"]
                item["records"] = windows["records"]
            if tested:
                require(item.get("sample") == ("client subscription" if kind == "event" else "client dispatch"),
                        (token, "Missing protocol sample"))
                item["hosts"] = [h for h in report["hosts"] if "OffScreen" in h]
        domains[domain].append(item)
    require(Counter(row["name"] for rows in domains.values() for row in rows if row["protocol"] == "observed")
            == Counter(observed), "Missing or ambiguous DevTools observation")
    return dict(commit=report["commit"], reference=reference["asset"]["sha256"],
                implementation=implementation["asset"]["sha256"], domains=domains)


def markdown(data):
    lines = ["## DevTools declarations", "",
             "The locked reference and implementation match on 13,240 declarations. Protocol counts cover specific "
             "commands and events in the shared OffScreen runs. Windows proxy and data samples are listed separately. "
             "Pending includes all declarations without a browser observation.", "",
             "| Domain | Matched | Observed | Pending | Proxy only | Data samples | Tested properties |", "|---|---:|---:|---:|---:|---:|---:|"]
    for domain, rows in sorted(data["domains"].items()):
        observed = sum(row["protocol"] == "observed" for row in rows)
        proxy = sum(row.get("sample", "").startswith("client ") and row["protocol"] != "observed" for row in rows)
        samples = sum(row.get("sample") in ("enum numeric round trip", "JSON round trip") for row in rows)
        properties = sum(bool(row.get("serialization", {}).get("complete")) for row in rows)
        lines.append(f"| {domain} | {len(rows)} | {observed} | {len(rows) - observed} | {proxy} | {samples} | {properties} |")
    return "\n".join(lines) + "\n"
