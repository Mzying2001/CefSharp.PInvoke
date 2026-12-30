"""Validate forwarded app-target events separately from native CEF observer coverage."""

import json
from pathlib import Path
import sys


def validate(report):
    if report["transport"] != "app-websocket-forwarded" or not report["targetId"]:
        raise ValueError("Missing app target")
    groups = {}
    for record in report["observations"]:
        raw = record["raw"]
        if not record["Id"] or record["Id"] != raw["identifier"]:
            raise ValueError("Socket identifier mismatch")
        groups.setdefault(record["Id"], []).append(record)

    expected = {(protocol, end) for protocol in ("TCP", "UDP") for end in ("Closed", "Aborted")}
    for rows in groups.values():
        protocol = "TCP" if rows[0]["query"] == "Network.directTCPSocketCreated" else "UDP"
        prefix = f"Network.direct{protocol}Socket"
        aborted = rows[-1]["query"] == prefix + "Aborted"
        names = ["Created", "Aborted"] if aborted else ["Created", "Opened", "ChunkSent", "ChunkReceived", "Closed"]
        if [row["query"] for row in rows] != [prefix + name for name in names]:
            raise ValueError("Unexpected socket lifecycle")
        if (protocol, names[-1]) not in expected:
            raise ValueError("Duplicate socket lifecycle")
        expected.remove((protocol, names[-1]))
        raw = [row["raw"] for row in rows]
        times = [item["timestamp"] for item in raw]
        if not all(a <= b for a, b in zip(times, times[1:])):
            raise ValueError("Out-of-order socket timestamps")
        port = report[protocol.lower() + "Port"]
        if not 0 < port <= 65535:
            raise ValueError("Invalid port")
        if aborted and protocol == "UDP":
            if raw[0]["options"] != {"localAddr": "127.0.0.1"}:
                raise ValueError("Unexpected UDP bind")
        else:
            addresses = [raw[0] if protocol == "TCP" else raw[0]["options"]]
            if not aborted:
                addresses.append(raw[1])
            for address in addresses:
                if address["remoteAddr"] != "127.0.0.1" or address["remotePort"] != port:
                    raise ValueError("Wrong echo endpoint")
        if aborted:
            error = "ConnectionRefused" if protocol == "TCP" else "AccessDenied"
            if rows[-1]["Value"] != error or raw[-1]["errorMessage"] != error:
                raise ValueError("Unexpected socket failure")
        else:
            expected_data = "AQID" if protocol == "TCP" else "BAUG"
            for row in rows[2:4]:
                payload = row["raw"] if protocol == "TCP" else row["raw"]["message"]
                if row["Value"] != expected_data or payload["data"] != expected_data:
                    raise ValueError("Wrong echo payload")
    if expected:
        raise ValueError("Missing socket lifecycle")


if __name__ == "__main__":
    directory = Path(sys.argv[1])
    for side in ("official", "replacement"):
        validate(json.loads((directory / f"socket-target-{side}.json").read_bytes()))
    print("12 paired app-target events via WebSocket forwarding, excluded from native delivery counts")
