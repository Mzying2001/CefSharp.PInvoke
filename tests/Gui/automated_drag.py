"""Cross-check WindowServer input with independent AppKit and renderer observations."""

import hashlib
import math
import re

from desktop_review import VERSIONS, read, require


def verify_timeline(window, driver, samples, pump):
    require(driver["desktopSession"] is True and driver["inputSource"] == "coregraphics",
            "Missing desktop session or unknown input source")
    require(driver["window"] == window["window"] > 0 and driver["pid"] == window["pid"] > 0,
            "Driver targeted a different window")
    events = driver["events"]
    # Quartz mouse moved, left down, left dragged, left up. Exactly one press per run.
    require(len(events) >= 5 and [e["type"] for e in events] == [5, 1] + [6] * (len(events) - 3) + [2],
            "Incomplete or interrupted mouse gesture")
    require(all(a["time"] < b["time"] for a, b in zip(events, events[1:])), "Unordered driver events")
    start, end = events[1], events[-1]
    require(all(event["number"] == start["number"] for event in events[2:])
            and all(b["deltaX"] == b["x"] - a["x"] > 0 for a, b in zip(events[1:], events[2:-1])),
            "Inconsistent mouse event number or drag delta")
    require(start["x"] == window["x"] and start["y"] == window["y"] and end["time"] - start["time"] >= 1.5
            and abs(end["x"] - start["x"]) + abs(end["y"] - start["y"]) >= 24, "Invalid title bar gesture")

    first = last = previous = None
    responses = 0
    for item in samples:
        before = item["before"]
        after = item.get("after")
        for point in (before, after) if after else (before,):
            if previous:
                require(previous["time"] <= point["time"] and previous["work"] <= point["work"]
                        and previous["moves"] <= point["moves"], "Non-monotonic AppKit samples")
            if first and point["time"] < end["time"]:
                require(point["down"] is True, "Button released during drag")
            previous = point
        if not after:
            continue
        require(item["value"] == 42 and before["down"] is True and before["moves"] > 0
                and start["time"] <= before["time"] < end["time"], "Invalid renderer request")
        if not after["down"]:
            require(after["time"] >= end["time"], "Premature button release")
            continue
        require(after["time"] <= end["time"], "Renderer reply outside drag")
        first = first or before
        last = after
        responses += 1

    require(previous and previous["time"] >= end["time"] and previous["down"] is False and pump["released"] is True,
            "No mouse release")
    require(responses >= 3 and responses == pump["responses"] and last["work"] - first["work"] == pump["calls"] > 0,
            "Missing renderer replies or CEF work during drag")
    duration = last["time"] - first["time"]
    require(duration >= 1.5 and math.isclose(duration, pump["duration"]) and last["moves"] >= 2
            and first["moves"] < last["moves"] and abs(last["dx"]) + abs(last["dy"]) >= 24
            and all(math.isfinite(last[k]) and last[k] == pump[k] for k in ("moves", "dx", "dy", "scale"))
            and pump["scale"] == window["scale"] > 0, "Insufficient or inconsistent AppKit movement")


def verify(path, commit):
    report = read(path)
    require(re.fullmatch("[0-9a-f]{40}", commit) and report["commit"] == commit and report["rid"] == "osx-arm64"
            and report["interactive"] is False and report["upstreamCommit"] == VERSIONS["upstreamCommit"]
            and report["cefVersion"] == VERSIONS["cef"]["version"]
            and report["cefApiHash"] == VERSIONS["cef"]["distributions"]["osx-arm64"]["apiHash"],
            "Wrong automation build")
    cases = {row["name"]: row for row in report["cases"]}
    require(len(cases) == len(report["cases"]) and
            set(cases) == {"sandboxed", "scaled", "popup", "nested-loop", "tracking-loop", "automated-drag"},
            "Incomplete automated AppKit suite")
    for row in cases.values():
        require(row["outcome"] == "Passed" and row["browserExitCode"] == 0 and row["forcedCleanup"] is False
                and row["shutdown"]["finalRoots"] == row["shutdown"]["pendingScripts"] == 0,
                "Unclean macOS exit")
    case = cases["automated-drag"]
    directory = path.parent / "automated-drag"
    window = read(directory / "window.json")
    driver = read(directory / "automation.json")
    pointer = read(directory / "pointer.json")
    focus = driver["focus"]
    require(pointer["window"] == window["window"] and focus
            and [e["type"] for e in focus] == [5, 1, 2] * (len(focus) // 3)
            and all(e["x"] == window["x"] and e["y"] == window["y"] + 60 for e in focus)
            and focus[1]["time"] <= pointer["pressed"] < pointer["released"] < driver["events"][1]["time"]
            and focus[-1]["time"] < driver["events"][1]["time"],
            "AppKit did not acknowledge a content click before dragging")
    pump = case["readiness"]["messagePump"]
    require(pump["automatedDrag"] is True and pump["physicalDrag"] is False
            and window["pid"] == case["browserPid"] == case["readiness"]["processId"]
            and case["remainingHelpers"] == 0, "Incorrect drag source, browser or helper cleanup")
    verify_timeline(window, driver, read(directory / "events.json"), pump)
    files = [path, directory / "window.json", directory / "pointer.json", directory / "automation.json", directory / "events.json"]
    for index, startup in enumerate(case["inputStartup"], 1):
        name = f"input-startup-{index}"
        folder = path.parent / name
        require(startup["name"] == name and startup["outcome"] == "InputUnavailable"
                and startup["browserExitCode"] == startup["remainingHelpers"] == 0 and startup["forcedCleanup"] is False
                and startup["shutdown"]["finalRoots"] == startup["shutdown"]["pendingScripts"] == 0
                and startup["readiness"]["messagePump"] == dict(inputReady=False, automatedDrag=False, physicalDrag=False)
                and not (folder / "automation.json").exists(), "Unclean or repeated drag attempt")
        clicks = read(folder / "undelivered.json")
        target = read(folder / "window.json")
        require(target["pid"] == startup["browserPid"] and [event["type"] for event in clicks] == [5, 1, 2] * 2
                and all(e["x"] == target["x"] and e["y"] == target["y"] + 60 for e in clicks),
                "Unexpected mouse input during startup")
        files.extend([folder / "window.json", folder / "undelivered.json"])
    for name in ("before", "dragging", "after"):
        status = driver["screenshots"][name]
        if status == "captured":
            image = directory / (name + ".png")
            require(image.read_bytes().startswith(b"\x89PNG\r\n\x1a\n"), "Invalid window screenshot")
            files.append(image)
        else:
            require(isinstance(status, str) and status.strip(), "Missing screenshot diagnostic")
    return dict(status="passed", commit=commit, rid=report["rid"], os=report["os"], cefVersion=report["cefVersion"],
                inputSource=driver["inputSource"], inputLaunches=len(case["inputStartup"]) + 1, messagePump=pump, screenshots=driver["screenshots"],
                sha256={p.relative_to(path.parent).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest() for p in files})
