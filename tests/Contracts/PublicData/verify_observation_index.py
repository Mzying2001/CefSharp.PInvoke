"""Reconcile the declaration index and host evidence for compatibility sign-off."""

from collections import Counter, defaultdict
import argparse
import csv
from hashlib import sha256
import json
from pathlib import Path

from compare_live_protocol import compare_commands, compare_events


def require(condition, message):
    if not condition:
        raise ValueError(message)


def load_json(path):
    return json.loads(path.read_bytes())


def rows(path):
    with path.open(encoding="utf-8-sig", newline="") as source:
        return list(csv.DictReader(source))


def validate(candidate, local):
    digests = {}

    def read(path, reader):
        digests[path.relative_to(candidate.parent).as_posix()] = sha256(path.read_bytes()).hexdigest()
        return reader(path)

    run = read(candidate / "run.json", load_json)
    verification = read(candidate / "verification.json", load_json)
    commit = run["headSha"]
    require(run["conclusion"] == "success" and len(run["jobs"]) == 24 and
            all(job["conclusion"] == "success" for job in run["jobs"]), "Candidate jobs")
    published = read(candidate / "evidence/candidate-verification/candidate-verification.json", load_json)
    require(verification == published and verification["commit"] == commit and verification["verifiedDigests"] > 0,
            "Candidate verification")
    require(str(verification["run"]) == str(run["databaseId"]), "Candidate run identity")
    host_report = read(candidate / "evidence/host-verification.json", load_json)
    require(host_report["commit"] == commit, "Host commit")
    manifest = read(local / "evidence/candidate-feed/package-contract.json", load_json)
    require(host_report["packageVersion"] == manifest["packageVersion"] and
            host_report["windowsPackages"] == manifest["packages"] and manifest["commit"] == commit, "Candidate feed")
    demos = read(local / "demo-smoke/results.json", load_json)
    require({(r["control"], r["configuration"]) for r in demos} ==
            {(control, mode) for control in ("WinForms", "Wpf") for mode in ("Debug", "Release")} and
            all(r["firstExit"] == r["relaunchExit"] == 0 and r["version"] == manifest["packageVersion"] and
                r["commit"] == commit for r in demos), "Demo smoke")

    bindings = {}
    for rid in ("win-x64", "linux-x64", "osx-arm64"):
        path, = (candidate / "evidence" / f"runtime-contracts-{rid}").rglob("runtime-binding.json")
        result = read(path, load_json)
        require(result["commit"] == commit and result["rid"] == rid and
                result["status"] == "passed" and result["productionUnresolvedReferences"] == 0, rid)
        bindings[rid] = result["productionResolvedReferences"]

    members = read(candidate / "supplement-members.csv", rows)
    interfaces = read(candidate / "supplement-interfaces.csv", rows)
    matrix = read(candidate / "supplement.csv", rows)
    member_keys = {(r["资产"], r["Token"]): r for r in members}
    require(len(members) == len(member_keys) == 682 and all(r["已全验"] == "True" for r in members), "Members")
    require(len(interfaces) == len({r["接口"] for r in interfaces}) == 102 and
            all(r["已通过"] == "True" and r["已全验成员"] == r["成员"] for r in interfaces) and
            sum(int(r["成员"]) for r in interfaces) == len(members), "Interfaces")
    hosts = defaultdict(Counter)
    cells = set()
    for row in matrix:
        host, key = row["宿主"], (row["资产"], row["Token"])
        member = member_keys[key]
        require((host, key) not in cells and row["提交"] == commit and row["签名"] == member["签名"] and
                row["摘要"] == member["SHA256"] and
                row["状态"] in ("verified", "inapplicable") and
                member[host] == row["状态"] + " / " + row["依据"], f"Host cell {host} {key}")
        cells.add((host, key))
        hosts[host][row["状态"]] += 1
    require(len(hosts) == 6 and len(matrix) == 4092 and all(sum(c.values()) == 682 for c in hosts.values()), "Host matrix")

    report = read(candidate / "replay/behavior-coverage.declarations.json", load_json)
    require(report["commit"] == commit, "Declaration commit")
    inventory = {(r["asset"], r["token"]): r for r in report["declarations"]}
    declaration_rows = read(local / "declaration-index.csv", rows)
    require(len(declaration_rows) == len(inventory) == 19160 and len(report["references"]) == 6, "Declaration count")
    observations = read(local / "observations/observations.json", load_json)
    protocol = read(local / "observations/live-links.json", load_json)
    command_pairs = [read(local / f"observations/{probe}-{side}.json", load_json)
                     for probe in ("live", "live-storage") for side in ("official", "replacement")]
    live_events = read(local / "observations/live-event-links.json", load_json)
    event_pairs = [read(local / f"observations/live-events-{side}.json", load_json) for side in ("official", "replacement")]
    require(observations["commit"] == protocol["commit"] == commit and observations["references"] == report["references"],
            "Supplemental identity")
    require(protocol["links"] == compare_commands(*command_pairs, report["declarations"]), "Live command index")
    require(live_events["commit"] == commit and live_events["links"] == compare_events(*event_pairs, report["declarations"]),
            "Live event index")
    linked = {(r["asset"], r["token"]): r for r in observations["links"]}
    commands = {(r["asset"], r["token"]): r for r in protocol["links"] if r["source"] == "proxy only"}
    delivered = {(r["asset"], r["token"]): r for r in live_events["links"] if r["source"] == "proxy only"}
    streams = {(r["asset"], r["token"]): r for r in observations["injectedEvents"].values() if r["source"] == "proxy only"}
    supplemental_tables = {}
    wire = read(local / "wire-official.json", load_json)
    stream_rows = read(local / "observations/event-stream-official.json", load_json)
    seen = set()
    groups = defaultdict(Counter)
    for row in declaration_rows:
        key = row["资产"], row["Token"]
        source = inventory[key]
        group, state, proof = row["分组"], row["原始分类"], row["本机补证"]
        require(key not in seen and row["被测提交"] == commit and row["SHA256"] == report["references"][key[0]]
                and row["签名"] == source["signature"] and row["名称"] == source["name"]
                and row["种类"] == source["kind"] and group == source["group"] and state == source["behavior"],
                f"Declaration identity {key}")
        seen.add(key)
        counts = groups[group]
        counts["declarations"] += 1
        if state == "pending":
            require(bool(proof) == (key in linked), f"Missing observation {key}")
            if proof:
                item = linked.pop(key)
                require(proof.endswith(".csv") and (local / proof).is_file() and item["records"] and
                        item["name"] == row["名称"] and item["signature"] == row["签名"], f"Broken observation {key}")
                if proof not in supplemental_tables:
                    evidence = read(local / proof, rows)
                    indexes = {(r["资产"], r["Token"]): r for r in evidence}
                    require(len(evidence) == len(indexes), f"Duplicate supplemental rows {proof}")
                    supplemental_tables[proof] = indexes
                entry = supplemental_tables[proof][key]
                require(entry["提交"] == commit and entry["签名"] == source["signature"], f"Stale supplemental record {key}")
                counts["supplemented"] += 1
            else:
                counts["pending"] += 1
                if source["kind"] == "method":
                    counts["pendingMethods"] += 1
        elif state == "proxy only":
            if key in commands:
                item = commands.pop(key)
                require(item["signature"] == source["signature"] and proof.startswith("observations/live-links.json#/links/"),
                        f"Broken protocol observation {key}")
                position = int(proof.rsplit("/", 1)[1])
                require(protocol["links"][position] == item, f"Incorrect protocol offset {key}")
                counts["protocolObserved"] += 1
            elif key in delivered:
                item = delivered.pop(key)
                require(key in streams and item["signature"] == source["signature"] and
                        proof.startswith("observations/live-event-links.json#/links/"), f"Broken live event observation {key}")
                streams.pop(key)
                position = int(proof.rsplit("/", 1)[1])
                require(position == item["record"] and live_events["links"][position] == item, f"Incorrect live event offset {key}")
                counts["eventObserved"] += 1
            elif key in streams:
                item = streams.pop(key)
                require(proof.startswith("observations/event-stream-official.json#/"), f"Missing stream observation {key}")
                position = int(proof.rsplit("/", 1)[1])
                event = stream_rows[position]
                require(position == item["record"] and event["type"] + "::" + event["name"] == row["名称"],
                        f"Incorrect event offset {key}")
                counts["eventInjected"] += 1
            else:
                require(not proof, f"Unknown proxy evidence {key}")
                counts["proxyOnly"] += 1
        elif state == "serialization sample only":
            require(proof.startswith("wire-official.json#/"), f"Missing wire boundary {key}")
            first, last = map(int, proof.split("#/", 1)[1].split(".."))
            require(0 <= first <= last < len(wire) and all(r["type"] == row["名称"] for r in wire[first:last + 1]),
                    f"Incorrect serialization offset {key}")
            counts["wireChecked"] += 1
    require(not (linked or commands or delivered or streams), "Unused records")
    totals = sum(groups.values(), Counter())
    return dict(commit=commit, run=run["databaseId"], attempt=run["attempt"], candidate=manifest["packageVersion"],
                verifiedDigests=verification["verifiedDigests"], members=len(members), interfaces=len(interfaces),
                matrix=hosts, productionReferences=bindings, declarations=totals, groups=groups,
                declarationsReviewed=not any(totals[k] for k in ("pending", "proxyOnly", "eventInjected")), inputs=digests)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate", type=Path, help="Completed Actions attempt directory")
    parser.add_argument("local", type=Path, help="Directory containing the supplemental evidence")
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    result = validate(args.candidate.resolve(), args.local.resolve())
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(dict(members=result["members"], interfaces=result["interfaces"],
                          declarations=result["declarations"], declarationsReviewed=result["declarationsReviewed"])))
