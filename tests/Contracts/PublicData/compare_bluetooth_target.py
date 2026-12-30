"""Check browser-level Bluetooth forwarding without counting it as direct CEF delivery."""

import json
from pathlib import Path
import sys


def validate(report):
    if report["transport"] != "browser-websocket-forwarded" or len(report["records"]) != 5:
        raise ValueError("Expected four forwarded operations and the page result")
    *events, page = report["records"]
    ids = [page[key] for key in ("address", "serviceId", "characteristicId", "descriptorId")]
    if (page["address"] != "02:00:00:00:00:01" or page["values"] != "79,65" or
            not all(isinstance(item, str) and item for item in ids) or len(set(ids)) != 4):
        raise ValueError("Unexpected device or read result")
    operations = [
        ("gatt", "address", "connection"),
        ("gatt", "address", "discovery"),
        ("characteristic", "characteristicId", "read"),
        ("descriptor", "descriptorId", "read"),
    ]
    for event, (kind, field, operation) in zip(events, operations, strict=True):
        if (event["method"] != f"BluetoothEmulation.{kind}OperationReceived" or
                event["raw"] != {field: page[field], "type": operation} or
                event["Id"] != page[field] or event["Operation"] != operation.capitalize()):
            raise ValueError(f"Incorrect {kind} {operation} delivery")


if __name__ == "__main__":
    directory = Path(sys.argv[1])
    for side in ("official", "replacement"):
        validate(json.loads((directory / f"bluetooth-target-{side}.json").read_bytes()))
    print("3 paired Bluetooth event types via WebSocket forwarding, excluded from native delivery counts")
