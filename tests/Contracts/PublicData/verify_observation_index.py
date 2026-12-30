"""Reconcile the declaration index and host evidence for compatibility sign-off."""

from collections import Counter, defaultdict
import argparse
import csv
from hashlib import sha256
import json
from pathlib import Path

from compare_live_protocol import compare_commands, compare_events
from compare_observations import verify as verify_observations


def require(condition, message):
    if not condition:
        raise ValueError(message)


def load_json(path):
    return json.loads(path.read_bytes())


def rows(path):
    with path.open(encoding="utf-8-sig", newline="") as source:
        return list(csv.DictReader(source))


def read_evidence(root, digests):
    def read(path, reader):
        digests[path.relative_to(root).as_posix()] = sha256(path.read_bytes()).hexdigest()
        return reader(path)
    return read


def validate(candidate, local):
    digests = {}
    read = read_evidence(candidate.parent, digests)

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

    declarations = validate_declarations(candidate, local, read)
    require(declarations["commit"] == commit, "Declaration commit")
    return dict(run=run["databaseId"], attempt=run["attempt"], candidate=manifest["packageVersion"],
                verifiedDigests=verification["verifiedDigests"], members=len(members), interfaces=len(interfaces),
                matrix=hosts, productionReferences=bindings, inputs=digests, **declarations)


def validate_declarations(candidate, local, read):
    report_path = candidate / "replay/behavior-coverage.declarations.json"
    report = read(report_path, load_json)
    commit = report["commit"]
    inventory = {(r["asset"], r["token"]): r for r in report["declarations"]}
    declaration_rows = read(local / "declaration-index.csv", rows)
    require(len(declaration_rows) == len(inventory) == 19160 and len(report["references"]) == 6, "Declaration count")
    observations = read(local / "observations/observations.json", load_json)
    protocol = read(local / "observations/live-links.json", load_json)
    command_paths = [local / f"observations/{probe}-{side}.json"
                     for probe in ("live", "live-storage", "live-document") for side in ("official", "replacement")]
    command_pairs = [read(path, load_json) for path in command_paths]
    live_events = read(local / "observations/live-event-links.json", load_json)
    event_paths = [local / f"observations/live-events-{side}.json" for side in ("official", "replacement")]
    event_pairs = [read(path, load_json) for path in event_paths]
    require(observations["commit"] == protocol["commit"] == commit and observations["references"] == report["references"],
            "Supplemental identity")
    differences = []
    reproduced = verify_observations(local / "observations", report_path, local / "windows-controls", differences)
    require(observations == reproduced, "Windows observation index or input digest")
    for evidence, paths in ((protocol, command_paths + event_paths), (live_events, event_paths)):
        digests = {path.name: sha256(path.read_bytes()).hexdigest() for path in [report_path, *paths]}
        require(evidence["inputs"] == digests, "Live protocol input digests")
    require(protocol["links"] == compare_commands(*command_pairs, *event_pairs, report["declarations"]), "Live command index")
    require(live_events["commit"] == commit and live_events["links"] == compare_events(*event_pairs, report["declarations"]),
            "Live event index")
    linked = {(r["asset"], r["token"]): r for r in observations["links"]}
    commands = {(r["asset"], r["token"]): r for r in protocol["links"] if r["source"] == "proxy only"}
    delivered = {(r["asset"], r["token"]): r for r in live_events["links"] if r["source"] == "proxy only"}
    streams = {(r["asset"], r["token"]): r for r in observations["injectedEvents"].values() if r["source"] == "proxy only"}
    supplemental_tables = {}
    wire = read(local / "wire-official.json", load_json)
    require(wire == read(local / "observations/wire-official.json", load_json), "Wire source mismatch")
    wire_indexes = defaultdict(list)
    for position, record in enumerate(wire):
        wire_indexes[record["type"]].append(position)
    stream_rows = read(local / "observations/event-stream-official.json", load_json)
    seen = set()
    gaps = {}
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
                entry = supplemental_tables[proof].pop(key)
                require(entry["提交"] == commit and entry["签名"] == source["signature"] and
                        entry["声明"] == source["name"] and entry["种类"] == source["kind"] and
                        entry["记录索引"].split(";") == item["records"], f"Stale supplemental record {key}")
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
                gaps[row["名称"]] = "eventInjected" if row["SHA256"] == REVIEWED_CORE else "unreviewed"
            else:
                require(not proof, f"Unknown proxy evidence {key}")
                counts["proxyOnly"] += 1
                gaps[row["名称"]] = "proxyOnly" if row["SHA256"] == REVIEWED_CORE else "unreviewed"
        elif state == "serialization sample only":
            require(proof.startswith("wire-official.json#/"), f"Missing wire boundary {key}")
            first, last = map(int, proof.split("#/", 1)[1].split(".."))
            indexes = wire_indexes.pop(row["名称"])
            require(first == indexes[0] and last == indexes[-1] and len(indexes) == last - first + 1,
                    f"Incorrect serialization offset {key}")
            counts["wireChecked"] += 1
    require(not (linked or commands or delivered or streams or wire_indexes or any(supplemental_tables.values())),
            "Unused records")
    totals = sum(groups.values(), Counter())
    return dict(commit=commit, declarations=totals, groups=groups, **review(totals, gaps, differences))


# Reviewed delivery gaps for the pinned reference. A new missing callback requires review.
REVIEWED_CORE = "7dbf193021497015d9e61e58d97f39850ebe922e38bb493d76e67b5341ba69b5"
DELIVERY_LIMITATIONS = {
    "CefSharp.DevTools.BluetoothEmulation.BluetoothEmulationClient::CharacteristicOperationReceived": "browserTarget",
    "CefSharp.DevTools.BluetoothEmulation.BluetoothEmulationClient::DescriptorOperationReceived": "browserTarget",
    "CefSharp.DevTools.BluetoothEmulation.BluetoothEmulationClient::GattOperationReceived": "browserTarget",
    "CefSharp.DevTools.Browser.BrowserClient::CrashAsync": "processTermination",
    "CefSharp.DevTools.Cast.CastClient::IssueUpdated": "deviceUnavailable",
    "CefSharp.DevTools.DOM.DOMClient::ShadowRootPopped": "notReproduced",
    "CefSharp.DevTools.Inspector.InspectorClient::WorkerScriptLoaded": "sessionDispatch",
    "CefSharp.DevTools.LayerTree.LayerTreeClient::LayerPainted": "notReproduced",
    "CefSharp.DevTools.Network.NetworkClient::DirectTCPSocketAborted": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectTCPSocketChunkReceived": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectTCPSocketChunkSent": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectTCPSocketClosed": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectTCPSocketCreated": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectTCPSocketOpened": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketAborted": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketChunkReceived": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketChunkSent": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketClosed": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketCreated": "applicationTarget",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketJoinedMulticastGroup": "isolatedApplication",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketLeftMulticastGroup": "isolatedApplication",
    "CefSharp.DevTools.Network.NetworkClient::DirectUDPSocketOpened": "applicationTarget",
    "CefSharp.DevTools.Overlay.OverlayClient::InspectPanelShowRequested": "notReproduced",
    "CefSharp.DevTools.Overlay.OverlayClient::InspectedElementWindowRestored": "notReproduced",
    "CefSharp.DevTools.Page.PageClient::InterstitialHidden": "notReproduced",
    "CefSharp.DevTools.Page.PageClient::InterstitialShown": "notReproduced",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::BeginTransactionRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::CancelRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::ConnectRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::ControlRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::DisconnectRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::EndTransactionRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::EstablishContextRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::GetAttribRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::GetStatusChangeRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::ListReadersRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::ReleaseContextRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::SetAttribRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::StatusRequested": "platform",
    "CefSharp.DevTools.SmartCardEmulation.SmartCardEmulationClient::TransmitRequested": "platform",
    "CefSharp.DevTools.Tethering.TetheringClient::Accepted": "portForwarding",
}


def review(totals, gaps, differences):
    require(len(gaps) == totals["eventInjected"] + totals["proxyOnly"], "Incomplete delivery inventory")
    limitations = {}
    for name, evidence in gaps.items():
        reason = DELIVERY_LIMITATIONS.get(name)
        expected = "proxyOnly" if reason == "processTermination" else "eventInjected"
        if reason and evidence == expected:
            limitations[name] = reason
    unknown = sorted(gaps.keys() - limitations.keys())
    complete = not totals["pending"] and not unknown
    return dict(declarationsReviewed=complete, nativeCoverageComplete=not gaps and not totals["pending"],
                deliveryLimitations=limitations, unreviewedDelivery=unknown, behaviorDifferences=differences,
                compatibilityAccepted=complete and not differences)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate", type=Path, help="Actions attempt directory with a replayed declaration report")
    parser.add_argument("local", type=Path, help="Directory containing the supplemental evidence")
    parser.add_argument("output", type=Path)
    parser.add_argument("--declarations-only", action="store_true",
                        help="Reconcile declaration evidence while candidate jobs are pending")
    parser.add_argument("--require-compatible", action="store_true",
                        help="Write the report and fail if compatibility review did not pass")
    args = parser.parse_args()
    candidate, local = args.candidate.resolve(), args.local.resolve()
    if args.declarations_only:
        digests = {}
        result = validate_declarations(candidate, local, read_evidence(candidate.parent, digests))
        result["inputs"] = digests
    else:
        result = validate(candidate, local)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    summary_keys = ("members", "interfaces", "declarations", "declarationsReviewed", "nativeCoverageComplete",
                    "behaviorDifferences", "compatibilityAccepted")
    print(json.dumps({key: result[key] for key in summary_keys if key in result}))
    if args.require_compatible and not result["compatibilityAccepted"]:
        raise SystemExit("Compatibility review failed")
