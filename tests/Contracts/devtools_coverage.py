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


def compare_domains(profile, report):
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
    domains = defaultdict(list)
    for token, (name, kind, signature) in entries.items():
        parts = name.split("::")[0].split(".")
        domain = parts[2] if len(parts) > 3 else "Common"
        tested = name in observed
        domains[domain].append(dict(token=token, name=name, kind=kind, signature=signature,
                                    protocol="observed" if tested else "pending"))
    require(Counter(row["name"] for rows in domains.values() for row in rows if row["protocol"] == "observed")
            == Counter(observed), "Missing or ambiguous DevTools observation")
    return dict(commit=report["commit"], reference=reference["asset"]["sha256"],
                implementation=implementation["asset"]["sha256"], domains=domains)


def markdown(data):
    lines = ["## DevTools declarations", "",
             "The locked reference and implementation match on 13,240 declarations. Protocol counts cover specific "
             "commands and events in the shared OffScreen runs. All other declarations remain uncredited.", "",
             "| Domain | Matched | Observed | Pending |", "|---|---:|---:|---:|"]
    for domain, rows in sorted(data["domains"].items()):
        observed = sum(row["protocol"] == "observed" for row in rows)
        lines.append(f"| {domain} | {len(rows)} | {observed} | {len(rows) - observed} |")
    return "\n".join(lines) + "\n"
