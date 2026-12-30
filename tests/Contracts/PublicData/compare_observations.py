"""Link paired Windows probe records to the pinned public declarations."""

from collections import defaultdict
from hashlib import sha256
import json
from pathlib import Path
import sys

from compare_settings import compare


def link(report, probes, managed):
    declarations = report["declarations"]
    methods = {}
    names = defaultdict(list)
    hits = defaultdict(set)
    for row in declarations:
        names[row["name"]].append(row)
        key = row["windows"].get("implementation")
        if key and row["kind"] == "method":
            if key in methods:
                raise ValueError(f"Ambiguous implementation {key}")
            methods[key] = row

    def add(row, source):
        if row["behavior"] == "pending":
            hits[row["asset"], row["token"]].add(source)

    def mark_type(name, source):
        row, = names[name]
        if row["kind"] != "type":
            raise ValueError(name)
        add(row, source)

    def mark(name, key, source):
        row = methods[key]
        if row["name"] != name:
            raise ValueError(f"{key} does not implement {name}")
        add(row, source)

    def mark_event(owner, record, source):
        name = owner + "::" + record["Name"]
        event, = names[name]
        assembly, _ = record["id"].split("/")
        if event["kind"] != "event" or not event["accessors"] or not event["asset"].endswith("/" + assembly + ".dll"):
            raise ValueError(name)
        for action in ("add", "remove"):
            accessor, = names[owner + "::" + action + "_" + record["Name"]]
            if accessor["asset"] != event["asset"] or accessor["token"] not in event["accessors"]:
                raise ValueError(name)
        add(event, source)

    if probes["self-host"] != [dict(main=-1, title="self-host", rendererExit=0, utilityExit=0, shutdown=True)]:
        raise ValueError("Unexpected SelfHost subprocess result")
    entry, = names["CefSharp.BrowserSubprocess.SelfHost::Main"]
    add(entry, "self-host/0")

    down, move, up = probes["stylus"]
    if ([(r["Name"], r["x"], r["y"], r["captured"]) for r in (down, move, up)] != [
            ("OnStylusDown", 240, 300, True), ("OnStylusMove", 340, 300, True), ("OnStylusUp", 340, 300, False)] or
            not 0 <= down["sentX"] < move["sentX"] == up["sentX"] or
            not 0 <= down["sentY"] == move["sentY"] == up["sentY"] or
            any(r["source"] != "synthetic pen" or r["type"] !=
                "CefSharp.Wpf.Experimental.ChromiumWebBrowserWithTouchSupport" for r in (down, move, up))):
        raise ValueError("Unexpected WPF stylus sequence")

    mixed_probes = ("request-context", "offscreen-lifecycle", "winforms-window")
    for probe in ("utilities", "extensions", "callbacks-fluent", "delegates", "accessibility", "render-handlers",
                  "managed-utilities", "managed-contracts", "extension-dispatch", "desktop-input-data",
                  "folder-download", "desktop-control-state", "wpf-keyboard", "desktop-popup",
                  "stylus", "handler-lifetime", *mixed_probes):
        for i, record in enumerate(probes[probe]):
            if probe in mixed_probes and "parameters" in record:
                continue
            source = f"{probe}/{i}"
            owner = record["type"]
            if probe == "desktop-input-data" and "offset" in record:
                field, = names[owner + "::" + record["name"]]
                if field["kind"] != "field":
                    raise ValueError(field["name"])
                add(field, source)
            elif probe in ("accessibility", "desktop-control-state", "wpf-keyboard", "render-handlers") and "/0x04" in record["id"]:
                field, = names[owner + "::" + record["Name"]]
                assembly, _ = record["id"].split("/")
                if field["kind"] != "field" or not field["asset"].endswith("/" + assembly + ".dll"):
                    raise ValueError(field["name"])
                add(field, source)
            elif probe in ("desktop-control-state", "winforms-window") and "/0x14" in record["id"]:
                mark_event(owner, record, source)
            elif probe in ("accessibility", "winforms-window") and "/0x17" in record["id"]:
                name = owner + "::" + record["Name"]
                prop, = names[name]
                assembly, _ = record["id"].split("/")
                if prop["kind"] != "property" or not prop["asset"].endswith("/" + assembly + ".dll"):
                    raise ValueError(name)
                accessors = [row for action in ("get_", "set_") for row in names[owner + "::" + action + record["Name"]]]
                if ({row["token"] for row in accessors if row["asset"] == prop["asset"]} != set(prop["accessors"]) or
                        not all(any(item.get("id") == row["windows"]["implementation"] for item in probes[probe]) for row in accessors)):
                    raise ValueError(name)
                add(prop, source)
            else:
                mark(owner + "::" + record["Name"], record["id"], source)
            mark_type(owner, source)

    for source, records in probes.items():
        if source not in ("objects", "native-windows", "url-requests", "runtime-cleanup", *mixed_probes) and not source.startswith("globals-"):
            continue
        for i, record in enumerate(records):
            if source in mixed_probes and "id" in record:
                continue
            owner = record["type"]
            if source == "runtime-cleanup" and set(record) == {"type"}:
                mark_type(owner, f"{source}/{i}")
                continue
            if source == "runtime-cleanup" and "field" in record:
                field, = names[owner + "::" + record["field"]]
                if field["kind"] != "field":
                    raise ValueError(field["name"])
                add(field, f"{source}/{i}")
                mark_type(owner, f"{source}/{i}")
                continue
            if source.startswith("globals-"):
                _, layer, mode = source.split("-")
                expected = "CefSharp.Core.Cef" if layer == "runtime" else "CefSharp.Cef"
                if (source == "globals-facade-external" and
                        owner == "CefSharp.Wpf.HwndHost.Handler.IntegratedMessageLoopBrowserProcessHandler" and
                        record["name"] in (".ctor", "OnScheduleMessagePumpWork", "Dispose")):
                    expected = owner
                if owner != expected or record["mode"] != mode:
                    raise ValueError(source)
            location = f"{source}/{i}"
            name = owner + "::" + record["name"]
            matches = []
            for row in names[name]:
                args = row["signature"].split(" (")[1].split(")")[0]
                types = [p.split("<")[0].rsplit(".", 1)[-1] for p in args.split(", ")] if args else []
                if types == record["parameters"]:
                    matches.append(row)
            row, = matches
            add(row, location)
            if source in ("native-windows", "url-requests", "offscreen-lifecycle") or record["name"] in (".ctor", "Create", "CreateWindowInfo", "Initialize", "InitializeAsync"):
                mark_type(owner, location)

    for source, records in probes.items():
        if source != "host-control" and not source.startswith("views-"):
            continue
        expected = "CefSharp." + source[6:] + ".ChromiumWebBrowser"
        for i, record in enumerate(records):
            owner = record["type"]
            if source != "host-control" and owner != expected:
                raise ValueError(source)
            name = owner + "::" + record["Name"]
            location = f"{source}/{i}"
            if "/0x14" in record["id"]:
                mark_event(owner, record, location)
            else:
                mark(name, record["id"], location)
                if source == "host-control" and record["Name"] == ".ctor":
                    mark_type(owner, location)

    for i, record in enumerate(probes["settings"]):
        source = f"settings/{i}"
        mark_type(record["type"], source)
        mark_type(record["owner"], source)
        mark(record["type"] + "::.ctor", record["constructor"], source)
        for field, prefix in (("getter", "get_"), ("setter", "set_")):
            mark(record["owner"] + "::" + prefix + record["property"], record[field], source)

    for i, record in enumerate(probes["structs"]):
        source = f"structs/{i}"
        name = record["type"]
        mark_type(name, source)
        if "method" in record:
            mark(name + "::ScaleByDpi", record["method"], source)
            continue
        if record["constructor"]:
            mark(name + "::.ctor", record["constructor"], source)
        for prop in record["values"]:
            mark(name + "::get_" + prop["Name"], prop["getter"], source)
            if prop["setter"]:
                mark(name + "::set_" + prop["Name"], prop["setter"], source)

    for probe in ("binding-members", "domain-data", "fields", "resources", "launch", "controls", "values", "callbacks", "payloads"):
        for i, record in enumerate(probes[probe]):
            source = f"{probe}/{i}"
            if probe == "resources" and "rejected" in record:
                continue
            owner = record["type"]
            if probe == "fields" and "id" not in record:
                field, = names[owner + "::" + record["name"]]
                if field["kind"] != "field":
                    raise ValueError(field["name"])
                add(field, source)
                continue
            name = owner + "::" + record["Name"]
            if probe == "payloads":
                # Runtime implementation tokens differ between the two backends.
                # These signatures have no nested generic arguments.
                candidates = []
                for row in names[name]:
                    args = row["signature"].split(" (")[1].split(")")[0]
                    if (len(args.split(",")) if args else 0) == record["arity"]:
                        candidates.append(row)
                row, = candidates
                add(row, source)
            else:
                mark(name, record["id"], source)
            if record["Name"] in (".ctor", "Create") or owner == "CefSharp.CefSharpSettings":
                mark_type(owner, source)

    for method, key in probes["binding"]["methods"].items():
        mark("CefSharp.JavascriptMessageReceivedEventArgs::" + method, key, "binding/methods/" + method)

    states = defaultdict(set)
    for i, sample in enumerate(managed):
        owner = sample["type"]
        states[owner].add(sample["active"])
        if methods[sample["constructor"]]["name"] != owner + "::.ctor":
            raise ValueError(owner)
        if "output" in sample:
            if not sample["output"] or not sample["accessors"]:
                raise ValueError(owner)
        else:
            expected = sample["direct"]
            if owner == "CefSharp.Handler.FrameHandler":
                expected = dict(expected, calls=["get_Identifier"])
            if sample["dispatch"] != expected:
                raise ValueError(owner)
        mark_type(owner, f"managed/{i}")
    if len(states) != 36 or any(flags != {True, False} for flags in states.values()):
        raise ValueError("Incomplete managed pairs")

    comparable_events = {
        "CefSharp.Internals.CefThread::Initialized",
        "CefSharp.Internals.MethodRunnerQueue::MethodInvocationComplete",
        "CefSharp.Internals.ConcurrentMethodRunnerQueue::MethodInvocationComplete",
        "CefSharp.Internals.JavascriptObjectRepository::ResolveObject",
        "CefSharp.Internals.JavascriptObjectRepository::ObjectBoundInJavascript",
        "CefSharp.Internals.JavascriptObjectRepository::ObjectsBoundInJavascript",
    }
    for row in declarations:
        actual_event = row["kind"] == "event" and (
            row["group"] in ("DevTools", "global") or row["name"] in comparable_events)
        if (row["kind"] == "property" or actual_event) and row["accessors"]:
            keys = [(row["asset"], token) for token in row["accessors"]]
            if all(key in hits for key in keys):
                for key in keys:
                    for source in hits[key]:
                        add(row, source)

    return [dict(asset=r["asset"], token=r["token"], name=r["name"], signature=r["signature"],
                 records=sorted(hits[r["asset"], r["token"]]))
            for r in declarations if (r["asset"], r["token"]) in hits]


def compare_released_status(left, right, differences):
    errors = []
    for records in (left, right):
        release, = (row for row in records if row["type"] == "CefSharp.Core.UrlRequest" and
                    row["name"] == "Dispose" and row["parameters"] == ["Boolean"])
        error = release.pop("statusAfterRelease", None)
        if error not in ("NullReferenceException", "ObjectDisposedException"):
            raise ValueError("Unexpected URL request status error after release")
        errors.append(error)
    if errors[0] != errors[1]:
        differences.append(dict(member="CefSharp.Core.UrlRequest::RequestStatus", operation="read after Dispose(true)",
                                official=errors[0], replacement=errors[1]))


def verify(folder, report_path, controls, differences=None):
    if differences is None:
        differences = []
    digests = {}

    def read(path):
        raw = path.read_bytes()
        digests[path.parent.name + "/" + path.name] = sha256(raw).hexdigest()
        return json.loads(raw)

    report = read(report_path)
    probes = {}
    counts = dict(settings=290, structs=17, resources=185, launch=59, controls=232, values=146,
                  callbacks=49, payloads=112, fields=27, binding=2, wire=9198)
    counts["delegates"] = 72
    counts["callbacks-fluent"] = 42
    counts["utilities"] = 59
    counts["extensions"] = 62
    counts["extension-dispatch"] = 78
    counts["request-context"] = 19
    counts["offscreen-lifecycle"] = 35
    counts["desktop-input-data"] = 47
    counts["stylus"] = 3
    counts["self-host"] = 1
    counts["runtime-cleanup"] = 41
    counts["managed-contracts"] = 45
    counts["folder-download"] = 6
    counts["desktop-control-state"] = 128
    counts["wpf-keyboard"] = 62
    counts["desktop-popup"] = 41
    counts["winforms-window"] = 29
    counts["handler-lifetime"] = 16
    counts["managed-utilities"] = 73
    counts["host-control"] = 66
    counts["render-handlers"] = 73
    counts["accessibility"] = 79
    counts["url-requests"] = 34
    counts["native-windows"] = 27
    counts["objects"] = 113
    counts["domain-data"] = 71
    counts["event-stream"] = 224
    counts["binding-members"] = 54
    counts.update({"views-OffScreen": 37, "views-WinForms": 45, "views-Wpf": 86, "views-Wpf.HwndHost": 80})
    for layer in ("runtime", "facade"):
        counts[f"globals-{layer}-loop"] = 10 if layer == "runtime" else 14
        counts[f"globals-{layer}-external"] = 9 if layer == "runtime" else 16
        for mode in ("default", "handler", "app", "checked", "async"):
            if layer == "runtime" and mode == "async":
                continue
            count = 7 if layer == "runtime" else 9
            counts[f"globals-{layer}-{mode}"] = count + ((54 if layer == "runtime" else 42) if mode == "default" else 0)
    for mode, count in counts.items():
        left, right = [read(folder / f"{mode}-{side}.json") for side in ("official", "replacement")]
        if len(left) != count or len(right) != count:
            raise ValueError(f"Incomplete {mode} records")
        if mode == "settings":
            compare(left, right, report["declarations"])
        else:
            if mode == "url-requests":
                compare_released_status(left, right, differences)
            if left != right:
                raise ValueError(f"Different {mode} records")
        probes[mode] = right
    if len({r["type"] for r in probes["wire"]}) != 838:
        raise ValueError("Missing serialization types")
    official, replacement = [read(controls / side / "managed.json") for side in ("official-results", "results")]
    if len(official) != 206 or official != replacement:
        raise ValueError("Different or incomplete managed records")
    events = {row["name"]: row for row in report["declarations"] if row["kind"] == "event"}
    methods = {row["windows"].get("implementation"): row for row in report["declarations"] if row["kind"] == "method"}
    streams = {}
    for i, event in enumerate(probes["event-stream"]):
        name = event["type"] + "::" + event["name"]
        row = events[name]
        if name in streams or row["behavior"] not in ("proxy only", "OffScreen protocol observed"):
            raise ValueError(name)
        for action in ("add", "remove"):
            accessor = methods["CefSharp.Core/" + event[action]]
            if (accessor["name"] != event["type"] + "::" + action + "_" + event["name"] or
                    accessor["asset"] != row["asset"] or accessor["token"] not in row["accessors"]):
                raise ValueError(name)
        streams[name] = dict(asset=row["asset"], token=row["token"], record=i, source=row["behavior"])
    links = link(report, probes, official)
    if len(links) != 3061:
        raise ValueError(f"Expected 3061 linked declarations, got {len(links)}")
    return dict(commit=report["commit"], references=report["references"], inputs=digests, links=links, injectedEvents=streams)


if __name__ == "__main__":
    folder, report_path, controls = map(Path, sys.argv[1:])
    differences = []
    result = verify(folder, report_path, controls, differences)
    if differences:
        print("Behavior differences:", json.dumps(differences))
    (folder / "observations.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(len(result["links"]), "pending declarations with supplemental observations")
