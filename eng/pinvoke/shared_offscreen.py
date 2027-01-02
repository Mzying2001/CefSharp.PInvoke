"""Record the same OffScreen scenario after the host has verified process shutdown."""

import base64
import hashlib
import json
from pathlib import Path
import platform
import re
import struct
import subprocess
import sys
import zlib


REPO = Path(__file__).resolve().parents[2]
PROJECT = REPO / "tests/Integration/SharedOffScreen"
PAGE = PROJECT.parent / "BrowserLifecycle/fixture/index.html"
VERSIONS = json.loads((REPO / "eng/pinvoke/versions.lock.json").read_text(encoding="utf-8-sig"))
DIFFERENCES = json.loads((PROJECT / "platform-differences.json").read_text())
TARGETS = {(rid, backend) for rid in VERSIONS["cef"]["distributions"]
           for backend in (("official", "replacement", "console") if rid.startswith("win-") else ("console",))}
DESKTOP = {target for target in TARGETS if target[1] != "console"}


def locked(component, path):
    package = next(p for p in VERSIONS["packages"] if p["id"] == f"CefSharp.{component}.NETCore")
    return (package["sharedAssets"] | package["ridAssets"].get("win-x64", {}))[path]


OFFICIAL_RUNTIME = {rid: assets[f"runtimes/{rid}/lib/net6.0/CefSharp.Core.Runtime.dll"]
                    for rid, assets in next(p for p in VERSIONS["packages"] if p["id"] == "CefSharp.Common.NETCore")["ridAssets"].items()}
OFFICIAL_CONTROL = locked("OffScreen", "lib/net6.0-windows7.0/CefSharp.OffScreen.dll")


def hashes(directory):
    return {key: hashlib.sha256((directory / f"{name}.dll").read_bytes()).hexdigest() for key, name in (
        ("control", "CefSharp.OffScreen"), ("runtime", "CefSharp.Core.Runtime"), ("business", "SharedOffScreen"))}


def check_png(path, width, height, points):
    return check_png_bytes(path.read_bytes(), width, height, points)


def check_png_bytes(image, width, height, points):
    if image[:8] != b"\x89PNG\r\n\x1a\n" or image[12:16] != b"IHDR":
        raise ValueError("DevTools did not return a PNG")
    actual_width, actual_height, depth, color_type, compression, filter_method, interlace = struct.unpack_from(">IIBBBBB", image, 16)
    if ((actual_width, actual_height, depth, compression, filter_method, interlace) != (width, height, 8, 0, 0, 0)
            or color_type not in (2, 6)):
        raise ValueError("Unexpected DevTools PNG layout")
    chunks = []
    position = 8
    while position < len(image):
        length, kind = struct.unpack_from(">I4s", image, position)
        if kind == b"IDAT":
            chunks.append(image[position + 8:position + 8 + length])
        position += length + 12
    pixels = zlib.decompress(b"".join(chunks))
    channels = 3 if color_type == 2 else 4
    stride = width * channels
    if len(pixels) != height * (stride + 1):
        raise ValueError("Unexpected PNG data length")
    previous = bytearray(stride)
    points_by_row = {}
    for x, y, rgb in points:
        points_by_row.setdefault(y, []).append((x, rgb))
    for y in range(height):
        offset = y * (stride + 1)
        filter_type, row = pixels[offset], bytearray(pixels[offset + 1:offset + 1 + stride])
        if filter_type > 4:
            raise ValueError("Invalid PNG filter")
        for x in range(stride):
            left = row[x - channels] if x >= channels else 0
            up = previous[x]
            upper_left = previous[x - channels] if x >= channels else 0
            if filter_type == 4:
                center = left + up - upper_left
                distances = (abs(center - left), abs(center - up), abs(center - upper_left))
                predictor = (left, up, upper_left)[distances.index(min(distances))]
            else:
                predictor = (0, left, up, (left + up) // 2)[filter_type]
            row[x] = (row[x] + predictor) & 255
        for x, rgb in points_by_row.get(y, ()):
            if bytes(row[x * channels:x * channels + 3]) != rgb:
                raise ValueError(f"DevTools screenshot color differs at {x},{y}")
        previous = row
    return len(image)


def text_hash(path):
    # Git worktrees can use either LF or CRLF for the same source.
    return hashlib.sha256(path.read_text(encoding="utf-8").encode()).hexdigest()


def source_hashes():
    linked = [PROJECT.parent / "OffScreenHost" / name for name in ("CookieFixture.cs", "DownloadFixture.cs", "RequestFixture.cs", "ResourceFixture.cs")]
    linked.append(PROJECT.parent / "BrowserLifecycle/fixture_server.py")
    return {path.name: text_hash(path) for path in sorted([*PROJECT.glob("*.cs"), *linked])}


def check_capture(directory):
    observations = json.loads((directory / "observations.json").read_text(encoding="utf-8-sig"))
    if set(observations) != {"json", "count", "promise", "exception", "afterNavigation"}:
        raise ValueError("Incomplete OffScreen observations")
    full, clip = directory / "screenshot.png", directory / "clip.png"
    left, right = bytes.fromhex("db3412"), bytes.fromhex("2468bc")
    check_png(full, 320, 240, [(x, y, left if x < 160 else right)
                              for x in (8, 80, 159, 160, 240, 311) for y in (8, 120, 231)])
    check_png(clip, 64, 40, [(x, y, left) for x in (1, 32, 62) for y in (1, 20, 38)])
    return observations, full, clip, left, right


EVENTS = ["CefSharp/0x060004ad:script-result", "CefSharp/0x060004aa:promise-result",
          "CefSharp.OffScreen/0x14000008:loaded:CEF_UI", "CefSharp.OffScreen/0x0600008c:reload-result"]


NETWORK = {"network.scheme", "network.request", "network.resolve", "network.tab", "network.protocol",
           "network.resource", "network.close", "network.filter", "request.renderer", "request.auth", "request.certificate"}
FRAME = {"frame.transition", "frame.post", "frame.focus", "frame.history"}
INTERACTIONS = {"download.transfer", "dialog.selection", "dialog.navigation", "dialog.close", "print.pdf", "permission.requests", "permission.prompt"}
MANAGED = NETWORK | FRAME | INTERACTIONS | {"devtools.detach", "drag.payload", "drag.reset", "time.roundtrip", "counter.cancel", "counter.lifecycle", "registration.unregister"}
VALUES = {"value." + kind for kind in ("Bool", "Dictionary", "Double", "Int", "List", "String", "disposed")}


# Property order in the locked CefSharp.dll. The coverage report also checks property and accessor tokens.
SETTINGS = """StandardFontFamily FixedFontFamily SerifFontFamily SansSerifFontFamily CursiveFontFamily FantasyFontFamily
DefaultFontSize DefaultFixedFontSize MinimumFontSize MinimumLogicalFontSize DefaultEncoding RemoteFonts Javascript
JavascriptCloseWindows JavascriptAccessClipboard JavascriptDomPaste ImageLoading ImageShrinkStandaloneToFit
TextAreaResize TabToLinks LocalStorage Databases WebGl ChromeStatusBubble ChromeZoomBubble BackgroundColor
WindowlessFrameRate""".split()


def setting_result(name, samples, host, rid):
    """Validate both inputs and their independent controls before comparing host outcomes."""
    def check(valid):
        if not valid:
            raise ValueError(f"Invalid {rid} {host} setting {name}: {samples}")

    check(isinstance(samples, list) and len(samples) == 2)
    if name == "DefaultFontSize":
        check([s["requested"] for s in samples] == [0, 23])
        for s in samples:
            check(s["metrics"][:4] == [1, 16, 160, 310] and s["preference"] == 16 and s["changed"] == 270)
        check(samples[0]["metrics"][4] == samples[1]["metrics"][4] > 0)
        return "16px for both inputs, 27px with profile preference"

    inputs = [s["input"] for s in samples]
    values = [s["result"] for s in samples]
    if name.endswith("FontFamily"):
        check(inputs == (["DejaVu Sans", "DejaVu Sans Mono"] if rid.startswith("linux-") else ["Arial", "Courier New"]))
        for index, widths in enumerate(values):
            check(len(widths) == 3 and min(widths) > 0 and widths[1] != widths[2] and widths[0] == widths[index + 1])
        check(values[0][1:] == values[1][1:])
        return "glyph widths match explicit families"
    if name in ("DefaultFixedFontSize", "MinimumFontSize", "MinimumLogicalFontSize"):
        check(inputs == ["0", "23"] and values[0] == values[1])
        computed, width, control = values[0]
        expected = {"DefaultFixedFontSize": 130, "MinimumFontSize": 50, "MinimumLogicalFontSize": 64}[name]
        # On macOS the 40% sample reports 9px in CSSOM while its 10em layout remains 64px.
        css = 90 if rid == "osx-arm64" and name == "MinimumLogicalFontSize" else expected
        check((computed, width, control) == (css, expected, 310))
        return "unchanged 10em layout, explicit 31px control"
    if name == "DefaultEncoding":
        check(inputs == ["windows-1252", "UTF-8"])
        check(values == [[encoding, "caf" + suffix, "Ã©", "é"] for encoding, suffix in zip(inputs, ("Ã©", "é"))])
        return "decoded fallback text"
    if name == "BackgroundColor":
        colors = [0xff275c94, 0xffa94625]
        check(inputs == list(map(str, colors)))
        for image, color in zip(values, colors):
            png = base64.b64decode(image, validate=True)
            w, h = struct.unpack_from(">II", png, 16)
            check(0 < w == h <= 64)
            check_png_bytes(png, w, h, [(x, y, color.to_bytes(4)[1:]) for x in range(w) for y in range(h)])
        return "decoded background pixels"
    if name == "WindowlessFrameRate":
        check(inputs == ["5", "30"])
        for rate, result in zip(inputs, values):
            check(result["rate"] == int(rate) and result["windowless"] is (host != "WinForms"))
            times = result["times"]
            check(len(times) == 7 and times[0] == 0 and all(b > a for a, b in zip(times, times[1:])))
        slow, fast = (v["times"][-1] for v in values)
        if host == "WinForms":
            check(slow < 1000 and fast < 1000)
            return "HWND readback, native refresh independent of OSR limit"
        check(slow >= 1000 and fast * 1.5 < slow)
        return "OSR rate readback and callback intervals"

    check(inputs == ["Enabled", "Disabled"])
    if name == "ImageShrinkStandaloneToFit":
        for natural, before, viewport, clicked in values:
            check(natural == clicked == 1200 and 0 < before == viewport < natural)
        return "both fit viewport, click restores intrinsic width"
    if name == "TextAreaResize":
        for index, sample in enumerate(values):
            before, after = sample["before"], sample["after"]
            check(len(before) == len(after) == 2 and min(before) > 0)
            check(all(abs(b - a - 30) <= 2 for a, b in zip(before, after)) if index == 0 else before == after)
        return "drag changes enabled geometry only"
    if name in ("ChromeStatusBubble", "ChromeZoomBubble"):
        for result in values:
            check(result["windowless"] is (host != "WinForms") and result["handle"] is (host in ("WinForms", "WPF")))
            check(not result["command"] and result["added"] == 0)
            if host in ("WinForms", "WPF"):
                check(result["windows"] > 0)
            if name == "ChromeStatusBubble":
                check((result["hover"] or result["status"]) and result["zoom"] == 0)
            else:
                check(abs(result["zoom"] - 1) < .001 and not result["hover"])
        return "embedded host without Chrome UI, hover or zoom confirmed"

    paste = [dict(script=[allowed, allowed], total=1 + int(allowed)) for allowed in (True, False)]
    expected = {
        "ImageLoading": ["1/1", "0/1"], "RemoteFonts": ["1/1", "0/1"],
        "Javascript": ["enabled", "disabled"], "JavascriptCloseWindows": ["script", "host"],
        "JavascriptAccessClipboard": paste, "JavascriptDomPaste": paste,
        "TabToLinks": [["first", "link"], ["first", "last"]], "LocalStorage": ["stored", "blocked"],
        "Databases": ["undefined/stored"] * 2, "WebGl": ["0,255,0,255", "unavailable"],
    }
    check(values == expected.get(name))
    return "Web SQL absent, IndexedDB read/write in both groups" if name == "Databases" else "enabled/disabled controls"


def settings_evidence(record, host, rid):
    component = host if host == "WinForms" else "Wpf" if host == "WPF" else "OffScreen"
    if (record.get("rid") != rid or record.get("control") != f"CefSharp.{component}.ChromiumWebBrowser"
            or set(record.get("observations", {})) != set(SETTINGS)):
        raise ValueError(f"Missing or mismatched {rid} {host} settings")
    results = {}
    for name, pair in record["observations"].items():
        reason = setting_result(name, pair, host, rid)
        # Compare effective sizes and glyph selection independently of device scale and installed fonts.
        if name == "DefaultFontSize":
            reason += f" ({pair[1]['metrics'][2]}px at 10em)"
        elif name in ("DefaultFixedFontSize", "MinimumFontSize", "MinimumLogicalFontSize"):
            reason += f" ({pair[1]['result'][1]}px at 10em)"
        elif name.endswith("FontFamily"):
            reason += " (proportional then fixed)"
        results[name] = reason
    return results


def settings_by_host(row):
    process = row["process"]
    records = {"OffScreen": process.get("probes", {}).get("settingsEffects", {})}
    if row["backend"] != "console":
        for host in ("WPF", "WinForms"):
            records[host] = process.get("desktopSettings", {}).get(host, {})
    return {host: settings_evidence(record, host, row["rid"]) for host, record in records.items()}


def validate_contracts(events, windowless=True, host="OffScreen"):
    for event in events:
        if event.startswith("control.") and event.split(".")[1] in {"WPF", "WinForms", "OffScreen"}:
            if event.split(".")[1] != host:
                raise ValueError(f"Foreign control assertion on {host}: {event}")
        if event.startswith("control.event."):
            prefix, _, phase = event.rpartition(".")
            if phase not in {"received", "detached"} or any(
                    prefix + "." + side not in events for side in ("received", "detached")):
                raise ValueError(f"Incomplete event evidence: {event}")
    required = MANAGED | VALUES if windowless else MANAGED
    if len(events) != len(set(events)) or not required.issubset(events):
        raise ValueError(f"Missing or duplicate object assertions: {required - set(events)}")


CALLBACKS = ["process.context", "process.schedule", "process.relaunch"]


def validate_callbacks(data):
    if (data["uiThread"] <= 0 or data["uiThread"] != data["contextThread"] or data["schedules"] <= 0
            or type(data["lastDelay"]) is not int or data["notified"] != 24 or data["shutdown"] is not True):
        raise ValueError("Incomplete console callback evidence")


def validate_process(row):
    process = row["process"]
    probes = process.get("probes", {})
    if row["rid"].startswith("linux-") and probes.get("displayPermissions") != ["permission.requests", "permission.prompt"]:
        raise ValueError("Missing X11 permission assertions")
    for key in ("texture", "wpfTexture"):
        if key not in probes:
            continue
        if key == "wpfTexture" and (row["backend"] == "console" or not row["rid"].startswith("win-")):
            raise ValueError("WPF texture on a foreign host")
        mode = probes[key]
        size = probes.get(key + "Width"), probes.get(key + "Height")
        if mode in ("texture:Bgra8888", "texture:Rgba8888"):
            if not row["rid"].startswith("win-") or not all(type(n) is int and n > 0 for n in size):
                raise ValueError("Texture claim without accelerated dirty bounds")
        elif mode != ("cpu" if row["rid"].startswith("win-") else "unsupported") or size != (0, 0):
            raise ValueError("Invalid fallback texture evidence")
    if "callbackProbe" in process:
        if row["backend"] != "console" or process.get("callbacks") != CALLBACKS:
            raise ValueError("Unexpected callback host or assertions")
        validate_callbacks(process["callbackProbe"])
    validate_contracts(process["contracts"])
    if "desktop" in process:
        if (row["backend"] == "console" or "wpf.control" not in process["desktop"]["WPF"]
                or "forms.control" not in process["desktop"]["WinForms"]):
            raise ValueError("Wrong desktop host assertions")
        validate_contracts(process["desktop"]["WPF"], host="WPF")
        validate_contracts(process["desktop"]["WinForms"], False, "WinForms")
    if (process["rid"] != row["rid"] or process["commit"] != row["commit"]
            or process["images"] != row["images"] or process["pid"] <= 0
            or not process["runtime"].startswith(".NET 8.")
            or process["host"] != "CefSharp.OffScreen.ChromiumWebBrowser"
            or process["events"] != EVENTS):
        raise ValueError("Invalid process or assertion evidence")


def normalize_spelling(host, claims):
    outcomes = [c for c in claims if c.startswith("host.dictionary.") and c != "host.dictionary.noSelection"]
    if len(outcomes) != 1 or outcomes[0] not in ("host.dictionary.corrected", "host.dictionary.unmarked"):
        raise ValueError(f"Invalid or ambiguous spelling outcome on {host}: {outcomes}")
    claims[claims.index(outcomes[0])] = "host.dictionary.checked"
    return outcomes[0].split(".")[-1]


def record_shared(directory, rid, backend, expected, callbacks=None):
    observations, full, clip, left, right = check_capture(directory)
    images = json.loads((directory / "images.json").read_text(encoding="utf-8-sig"))
    if images != expected:
        raise ValueError(f"Loaded assemblies differ from the staged inputs for {rid} {backend}")
    cef = VERSIONS["cef"]
    report = dict(commit=subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=REPO, text=True).strip(),
                  upstreamCommit=VERSIONS["upstreamCommit"], cefVersion=cef["version"], apiVersion=cef["apiVersion"],
                  apiHash=cef["distributions"][rid]["apiHash"], rid=rid, backend=backend, os=platform.platform(),
                  tfm="net8.0" if backend == "console" else "net8.0-windows", pageSha256=text_hash(PAGE),
                  images=images, expected=expected,
                  process=json.loads((directory / "process.json").read_text(encoding="utf-8-sig")),
                  sources=source_hashes(),
                  observations=observations, pngSha256=[hashlib.sha256(path.read_bytes()).hexdigest() for path in (full, clip)],
                  pixels={"full": [320, 240, left.hex(), right.hex()], "clip": [64, 40, left.hex()]},
                  exitCode=0, forcedCleanup=False, remainingHelpers=0)
    renderer = directory.parent / "renderer" / "renderer.json"
    if callbacks is not None:
        report["process"]["renderer"] = {".NET 8 OffScreen": json.loads(renderer.read_text())}
        report["process"]["callbackProbe"] = json.loads(callbacks.read_text(encoding="utf-8"))
        if rid != "osx-arm64":
            report["process"]["callbackProbe"].update(json.loads((callbacks.parents[1] / "pump/pump.json").read_text()))
        report["process"]["callbacks"] = CALLBACKS.copy()
    if backend != "console" and (directory / "browser.json").exists():
        desktop = json.loads((directory / "browser.json").read_text(encoding="utf-8-sig"))
        if "wpfContracts" in desktop:
            provider = "official" if backend == "official" else "replacement"
            custom = directory.parent / f"renderer-{provider}" / "browser.json"
            if custom.exists():
                observed = json.loads(custom.read_text(encoding="utf-8-sig"))
                if observed["exitCode"] or not observed["isShutdown"] or observed["shutdownThread"] != observed["ownerThread"]:
                    raise ValueError("Custom renderer fixture did not shut down")
                report["process"]["renderer"] = {h: observed[h] for h in ("WPF", "WinForms", "Desktop OffScreen")}
            loop = directory.parent / f"loop-{provider}-external" / "loop.json"
            if json.loads(loop.read_text()) != dict(external=True, scheduled=True, initialized=True, shutdown=True):
                raise ValueError("Incomplete application callback evidence")
            if desktop["relaunch"] != {"sync": 24, "async": 24}:
                raise ValueError("Unexpected relaunch exit codes")
            report["process"]["callbacks"] = CALLBACKS.copy()
            texture = desktop["wpfTexture"]
            report["process"]["probes"].update(wpfTexture=texture["Mode"], wpfTextureWidth=texture["Width"],
                                               wpfTextureHeight=texture["Height"])
            report["process"]["desktopSettings"] = dict(WPF=desktop["wpfSettings"], WinForms=desktop["gui"]["formsSettings"])
            report["process"]["desktop"] = dict(WPF=desktop["wpfContracts"],
                                                WinForms=desktop["gui"]["checks"]["formsContracts"])
    if rid.startswith("linux-"):
        display = json.loads((directory.parent / "display/permissions.json").read_text())
        claims = report["process"]["contracts"]
        if display != ["permission.requests", "permission.prompt"] or "permission.prompt" in claims:
            raise ValueError("Missing or misplaced X11 permission prompt")
        claims.insert(claims.index("permission.requests"), display[1])
        report["process"]["probes"]["displayPermissions"] = display
    # A system dictionary may be absent. Compare the common check and retain the actual outcome per host.
    process = report["process"]
    if "print.appkit" in process["contracts"]:
        if rid != "osx-arm64" or process["contracts"].count("print.appkit") != 1:
            raise ValueError("Invalid AppKit print evidence")
        process["contracts"].remove("print.appkit")
        process["probes"]["printPanel"] = "cancelled"
    spelling = {}
    disconnects = []
    for host, claims in {"OffScreen": process["contracts"], **process.get("desktop", {})}.items():
        if "audio.disconnected" in claims:
            if claims.count("audio.disconnected") != 1 or "audio.stream" not in claims:
                raise ValueError(f"Invalid audio recovery on {host}")
            claims.remove("audio.disconnected")
            disconnects.append(host)
        spelling[host] = normalize_spelling(host, claims)
    process["probes"]["audioDisconnects"] = disconnects
    process["probes"]["spelling"] = spelling
    dictionary = directory / "profile/Default/Custom Dictionary.txt"
    words = dictionary.read_text(encoding="utf-8").splitlines() if dictionary.exists() else []
    report["process"]["probes"]["dictionary"] = sorted(set(words) & {"cefoffscreenword", "cefwpfword", "cefformsword"})
    validate_process(report)
    (directory / "shared-offscreen.json").write_text(json.dumps(report, indent=2) + "\n")
    return report


def desktop_claims(row):
    return {host: sorted(names) for host, names in row["process"].get("desktop", {}).items()}


def compare(reports, targets=TARGETS):
    by_target = {(row["rid"], row["backend"]): row for row in reports}
    if len(reports) != len(targets) or set(by_target) != targets:
        raise ValueError(f"Missing, duplicate or unexpected OffScreen evidence: {list(by_target)}")
    baseline = by_target.get(("win-x64", "official")) or next(row for row in reports if row["backend"] == "official")
    if (baseline["sources"] != source_hashes() or baseline["pageSha256"] != text_hash(PAGE)
            or baseline["upstreamCommit"] != VERSIONS["upstreamCommit"]
            or baseline["cefVersion"] != VERSIONS["cef"]["version"] or baseline["apiVersion"] != VERSIONS["cef"]["apiVersion"]):
        raise ValueError("Shared OffScreen inputs differ from this checkout")
    reference = settings_by_host(baseline)
    for (rid, backend), row in by_target.items():
        for host, effects in settings_by_host(row).items():
            if effects != reference[host]:
                raise ValueError(f"Settings differ on {rid} {backend} {host}")
        validate_process(row)
        if backend == "replacement":
            for key in ("texture", "wpfTexture"):
                if row["process"].get("probes", {}).get(key) != by_target[rid, "official"]["process"].get("probes", {}).get(key):
                    raise ValueError(f"Desktop {key} delivery differs from official Windows")
        expected_contracts = baseline["process"]["contracts"]
        if not rid.startswith("win-"):
            expected_contracts = [claim for claim in expected_contracts if claim != "print.windows"]
        # Spelling outcomes sort on opposite sides of noSelection before normalization.
        # Compare claim names with multiplicity, leaving the ordered event traces intact.
        if (sorted(row["process"]["contracts"]) != sorted(expected_contracts)
                or backend != "console" and desktop_claims(row) != desktop_claims(baseline)):
            raise ValueError(f"Object assertions differ from official Windows: {rid} {backend}")
        images = row.get("images", {})
        if (images != row.get("expected") or set(images) != {"control", "runtime", "business"}
                or not all(isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value) for value in images.values())
                or images["business"] != baseline["images"]["business"]
                or (images["runtime"] == OFFICIAL_RUNTIME.get(rid)) != (backend == "official")
                or (images["control"] == OFFICIAL_CONTROL) != (backend != "console")
                or (rid.startswith("win-") and backend == "console"
                    and images["runtime"] != by_target[rid, "replacement"]["images"]["runtime"])):
            raise ValueError(f"Invalid OffScreen images for {rid} {backend}")
        if (row["apiHash"] != VERSIONS["cef"]["distributions"][rid]["apiHash"]
                or row["tfm"] != ("net8.0" if backend == "console" else "net8.0-windows")
                or row["exitCode"] != 0 or row["forcedCleanup"] or row["remainingHelpers"] != 0):
            raise ValueError(f"Invalid ABI, TFM or exit for {rid} {backend}")
        changed = [key for key in (row.keys() | baseline.keys()) - DIFFERENCES.keys()
                   if key not in row or key not in baseline or row[key] != baseline[key]]
        if changed or row.keys() != baseline.keys():
            raise ValueError(f"{rid} {backend} differs from official Windows: {changed}")
    return dict(status="passed", commit=baseline["commit"], allowedDifferences=DIFFERENCES, runs=reports)


def compare_windows(rows, rid):
    if any("desktop" not in row["process"] for row in rows):
        raise ValueError("Missing Windows desktop contracts")
    compare(rows, {target for target in DESKTOP if target[0] == rid})
    # The desktop pair must still agree on the optional audio recovery check.
    for host in ("WPF", "WinForms"):
        if len({host in row["process"]["probes"]["audioDisconnects"] for row in rows}) != 1:
            raise ValueError(f"Audio disconnect evidence differs on {host}")


if __name__ == "__main__":
    if sys.argv[1] == "windows":
        rid = sys.argv[2]
        official, replacement, original, managed = map(Path, sys.argv[3:])
        rows = [record_shared(official, rid, "official", hashes(original)),
                record_shared(replacement, rid, "replacement", hashes(managed))]
        compare_windows(rows, rid)
    elif sys.argv[1] == "console":
        record_shared(Path(sys.argv[2]), sys.argv[4], "console", hashes(Path(sys.argv[3])))
    elif sys.argv[1] == "compare":
        root = Path(sys.argv[2])
        result = compare([json.loads(path.read_text()) for path in sorted(root.rglob("shared-offscreen.json"))])
        (root / "shared-comparison.json").write_text(json.dumps(result, indent=2) + "\n")
    else:
        sys.exit("Use windows <official> <replacement> <official-app> <managed-app> or compare <reports directory>")
