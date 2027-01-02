"""Reject invalid or mismatched host evidence without starting CEF."""

import copy
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "eng/pinvoke"))
import shared_offscreen as checks


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        # Synthetic process fixtures exercise the other report checks independently of browser measurements.
        self.settings = patch.object(checks, "settings_by_host", return_value={})
        self.settings.start()
        self.addCleanup(self.settings.stop)
        self.rows = [dict(rid=rid, backend=backend, os="test", commit="same",
                          apiHash=checks.VERSIONS["cef"]["distributions"][rid]["apiHash"],
                          tfm="net8.0" if backend == "console" else "net8.0-windows",
                          observations={"count": 42}, sources=checks.source_hashes(), pageSha256=checks.text_hash(checks.PAGE),
                          upstreamCommit=checks.VERSIONS["upstreamCommit"], cefVersion=checks.VERSIONS["cef"]["version"],
                          apiVersion=checks.VERSIONS["cef"]["apiVersion"],
                          pixels={"full": [320, 240]}, pngSha256=[rid],
                          exitCode=0, forcedCleanup=False, remainingHelpers=0)
                     for rid, backend in sorted(checks.TARGETS)]

        for row in self.rows:
            row["images"] = dict(business="1" * 64,
                                 runtime=checks.OFFICIAL_RUNTIME[row["rid"]] if row["backend"] == "official" else "2" * 64,
                                 control="3" * 64 if row["backend"] == "console" else checks.OFFICIAL_CONTROL)
            row["expected"] = row["images"].copy()

            row["process"] = dict(rid=row["rid"], commit=row["commit"], images=row["images"].copy(),
                                  pid=1, runtime=".NET 8.0", host="CefSharp.OffScreen.ChromiumWebBrowser",
                                  contracts=sorted(checks.MANAGED | checks.VALUES), events=checks.EVENTS.copy())

            if row["rid"].startswith("linux-"):
                row["process"]["probes"] = dict(displayPermissions=["permission.requests", "permission.prompt"])

    def test_linux_requires_separate_x11_confirmation(self):
        row = next(row for row in self.rows if row["rid"] == "linux-x64")
        row["process"]["probes"]["displayPermissions"].pop()
        with self.assertRaisesRegex(ValueError, "X11 permission"):
            checks.compare(self.rows)

    def test_control_evidence_is_local_and_paired(self):
        base = sorted(checks.MANAGED | checks.VALUES)
        pair = ["control.event.ConsoleMessage." + side for side in ("received", "detached")]
        checks.validate_contracts(base + pair)
        for invalid in (pair[:1], pair[1:], pair * 2, ["control.WPF.created"], ["control.WinForms.created"]):
            with self.assertRaises(ValueError):
                checks.validate_contracts(base + invalid)
        with self.assertRaises(ValueError):
            checks.validate_contracts(base + ["control.OffScreen.created"], host="WPF")

    def test_normalized_spelling_order_preserves_claim_counts(self):
        pair = ["host.dictionary.checked", "host.dictionary.noSelection"]
        for row in self.rows:
            row["process"]["contracts"].extend(pair if row["backend"] == "official" else pair[::-1])
        checks.compare(self.rows)
        self.rows[0]["process"]["contracts"].append(pair[0])
        with self.assertRaisesRegex(ValueError, "duplicate object assertions"):
            checks.compare(self.rows)

    def test_desktop_spelling_preserves_outcomes_and_other_claims(self):
        rows = [row for row in self.rows if row["rid"] == "win-x64" and row["backend"] != "console"]
        with self.assertRaisesRegex(ValueError, "Missing Windows desktop"):
            checks.compare_windows(rows, "win-x64")
        for row in rows:
            desktop = row["process"]["desktop"] = {}
            spelling = {}
            for host, marker in (("WPF", "wpf.control"), ("WinForms", "forms.control")):
                corrected = (host == "WPF") == (row["backend"] == "official")
                outcome = "corrected" if corrected else "unmarked"
                claims = sorted(checks.MANAGED | checks.VALUES | {marker, "host.dictionary.noSelection",
                                                                 "host.dictionary." + outcome})
                spelling[host] = checks.normalize_spelling(host, claims)
                self.assertEqual(outcome, spelling[host])
                desktop[host] = claims
            row["process"]["probes"] = {"spelling": spelling, "audioDisconnects": []}
        checks.compare_windows(rows, "win-x64")
        for host in ("WPF", "WinForms"):
            changed = copy.deepcopy(rows)
            changed[1]["process"]["desktop"][host].remove("host.dictionary.noSelection")
            with self.assertRaisesRegex(ValueError, "Object assertions differ"):
                checks.compare_windows(changed, "win-x64")
            changed = copy.deepcopy(rows)
            changed[1]["process"]["probes"]["audioDisconnects"].append(host)
            with self.assertRaisesRegex(ValueError, "Audio disconnect evidence"):
                checks.compare_windows(changed, "win-x64")

    def test_spelling_requires_one_valid_raw_outcome(self):
        for outcomes in ([], ["unknown"], ["corrected", "corrected"], ["unmarked", "corrected"],
                         ["corrected", "checked"], ["unmarked", "unknown"]):
            with self.subTest(outcomes=outcomes), self.assertRaisesRegex(ValueError, "spelling outcome"):
                checks.normalize_spelling("WPF", ["host.dictionary." + value for value in outcomes])

    def test_native_print_evidence_is_windows_only(self):
        for row in self.rows:
            if row["rid"].startswith("win-"):
                row["process"]["contracts"].append("print.windows")
        checks.compare(self.rows)
        other = next(row for row in self.rows if row["rid"] != "win-x64")
        other["process"]["contracts"].append("print.windows")
        with self.assertRaisesRegex(ValueError, "Object assertions"):
            checks.compare(self.rows)

    def test_setting_controls(self):
        pair = [{"input": "Enabled", "result": "1/1"}, {"input": "Disabled", "result": "0/1"}]
        check = checks.setting_result
        self.assertTrue(check("ImageLoading", pair, "WPF", "win-x64"))
        for bad in (pair[:1], pair[::-1], [pair[0], dict(pair[1], result="1/1")],
                    [dict(pair[0], result="0/1"), pair[1]], [pair[0], dict(pair[1], result="0/0")]):
            with self.assertRaises(ValueError):
                check("ImageLoading", bad, "WPF", "win-x64")
        with self.assertRaises(ValueError):
            check("Javascript", pair, "WPF", "win-x64")

    def test_ignored_setting_requires_positive_control(self):
        samples = [dict(requested=value, metrics=[1, 16, 160, 310, 100], preference=16, changed=270)
                   for value in (0, 23)]
        self.assertTrue(checks.setting_result("DefaultFontSize", samples, "WPF", "win-x64"))
        samples[1]["changed"] = 160
        with self.assertRaises(ValueError):
            checks.setting_result("DefaultFontSize", samples, "WPF", "win-x64")

    def test_missing_effects_even_on_both_sides(self):
        self.settings.stop()
        with self.assertRaisesRegex(ValueError, "settings"):
            checks.compare(self.rows)

    def test_frame_timing_needs_distinct_steady_state_callbacks(self):
        samples = [dict(input=str(rate), result=dict(windowless=False, rate=rate, times=[0, 15, 30, 46, 61, 77, 93]))
                   for rate in (5, 30)]
        self.assertTrue(checks.setting_result("WindowlessFrameRate", samples, "WinForms", "win-x64"))
        samples[0]["result"]["times"] = [0, 0, 14, 29, 45, 60, 76]
        with self.assertRaisesRegex(ValueError, "WindowlessFrameRate"):
            checks.setting_result("WindowlessFrameRate", samples, "WinForms", "win-x64")

    def test_webgl_needs_a_working_context(self):
        samples = [dict(input=state, result="unavailable") for state in ("Enabled", "Disabled")]
        with self.assertRaisesRegex(ValueError, "WebGl"):
            checks.setting_result("WebGl", samples, "OffScreen", "linux-x64")
        samples[0]["result"] = "0,255,0,255"
        self.assertTrue(checks.setting_result("WebGl", samples, "OffScreen", "linux-x64"))

    def test_logical_size_cssom_is_platform_specific_but_layout_is_shared(self):
        samples = [dict(input=size, result=[90, 64, 310]) for size in ("0", "23")]
        check = checks.setting_result
        self.assertTrue(check("MinimumLogicalFontSize", samples, "OffScreen", "osx-arm64"))
        with self.assertRaises(ValueError):
            check("MinimumLogicalFontSize", samples, "OffScreen", "win-x64")
        samples[1]["result"][1] = 90
        with self.assertRaises(ValueError):
            check("MinimumLogicalFontSize", samples, "OffScreen", "osx-arm64")

    def test_settings_host_identity(self):
        record = dict(control="CefSharp.WinForms.ChromiumWebBrowser", rid="win-x64", observations={})
        for host, rid in (("WPF", "win-x64"), ("WinForms", "linux-x64"), ("WinForms", "win-x64")):
            with self.assertRaises(ValueError):
                checks.settings_evidence(record, host, rid)

    def test_missing_shared_callback_even_on_both_sides(self):
        for claim in checks.NETWORK | checks.FRAME | checks.INTERACTIONS | {"devtools.detach"}:
            with self.subTest(claim=claim), self.assertRaisesRegex(ValueError, claim):
                checks.validate_contracts(sorted((checks.MANAGED | checks.VALUES) - {claim}))

    def test_swapped_desktop_claims(self):
        rows = copy.deepcopy(self.rows)
        for row in rows:
            if row["backend"] != "console":
                row["process"]["desktop"] = {"WinForms": sorted(checks.MANAGED | checks.VALUES | {"wpf.control"}),
                                             "WPF": sorted(checks.MANAGED | checks.VALUES | {"forms.control"})}
        with self.assertRaises(ValueError):
            checks.compare(rows)

    def test_cpu_frame_cannot_claim_acceleration(self):
        row = next(row for row in self.rows if row["backend"] == "console" and row["rid"] == "win-x64")
        row["process"]["probes"] = dict(texture="cpu", textureWidth=0, textureHeight=0)
        checks.compare(self.rows)
        row["process"]["probes"]["texture"] = "texture:Bgra8888"
        with self.assertRaisesRegex(ValueError, "dirty bounds"):
            checks.compare(self.rows)

    def test_wpf_texture_requires_a_matching_desktop_observation(self):
        row = next(row for row in self.rows if row["backend"] == "replacement")
        row["process"]["probes"] = dict(wpfTexture="texture:Bgra8888", wpfTextureWidth=160, wpfTextureHeight=120)
        with self.assertRaisesRegex(ValueError, "wpfTexture"):
            checks.compare(self.rows)
        console = next(row for row in self.rows if row["backend"] == "console" and row["rid"] == "win-x64")
        console["process"]["probes"] = row["process"].pop("probes")
        with self.assertRaisesRegex(ValueError, "foreign host"):
            checks.compare(self.rows)

    def test_windows_shutdown_ignores_reused_ids_but_keeps_both_helper_modes(self):
        from verify_offscreen_host import windows_renderers
        app = Path("OffScreenHost.exe")
        tasks = '"Unrelated.exe","16920","Console"\n"Backend.Subprocess.exe","32","Console"\n"offscreenhost.EXE","55","Console"'
        self.assertEqual({"32", "55"}, windows_renderers(tasks, app))
        for invalid in ("", "unparseable", '"Backend.Subprocess.exe","unknown"'):
            with self.assertRaises(ValueError):
                windows_renderers(invalid, app)

    def test_callback_evidence(self):
        row = next(row for row in self.rows if row["backend"] == "console")
        probe = dict(uiThread=1, contextThread=1, schedules=3, lastDelay=0, notified=24, shutdown=True)
        row["process"].update(callbackProbe=probe, callbacks=checks.CALLBACKS.copy())
        checks.compare(self.rows)
        for key, value in (("schedules", 0), ("contextThread", 2), ("notified", 0), ("shutdown", False)):
            row["process"]["callbackProbe"] = dict(probe, **{key: value})
            with self.assertRaises(ValueError):
                checks.compare(self.rows)
        row["process"]["callbackProbe"] = probe
        row["process"]["callbacks"].pop()
        with self.assertRaises(ValueError):
            checks.compare(self.rows)

    def test_invalid_evidence(self):
        for key, value in (("contracts", []), ("commit", "stale"), ("rid", "wrong"), ("events", checks.EVENTS[:2]),
                           ("events", ["CefSharp/0x060004ae:script-result", *checks.EVENTS[1:]])):
            rows = copy.deepcopy(self.rows)
            rows[0]["process"][key] = value
            with self.subTest(key=key), self.assertRaises(ValueError):
                checks.compare(rows)

    def test_wrong_assemblies(self):
        for name in ("runtime", "control", "business"):
            for row in self.rows:
                rows = copy.deepcopy(self.rows)
                rows[self.rows.index(row)]["images"][name] = "4" * 64
                with self.assertRaises(ValueError):
                    checks.compare(rows)
        for name, value in (("control", checks.OFFICIAL_CONTROL), ("runtime", "4" * 64), ("business", "5" * 64)):
            rows = copy.deepcopy(self.rows)
            console = next(row for row in rows if row["backend"] == "console" and row["rid"] == "win-x64")
            console["images"][name] = console["expected"][name] = value
            with self.assertRaises(ValueError):
                checks.compare(rows)

    def test_platform_differences(self):
        self.assertEqual("passed", checks.compare(self.rows)["status"])

    def test_missing_or_duplicate_report(self):
        for rows in (self.rows[1:], self.rows + self.rows[:1]):
            with self.assertRaises(ValueError):
                checks.compare(rows)

    def test_mismatch(self):
        for key, value in dict(commit="other", sources={}, observations={}, pixels={}, apiHash="wrong",
                               exitCode=1, forcedCleanup=True, remainingHelpers=1, unlisted=True).items():
            rows = copy.deepcopy(self.rows)
            rows[0][key] = value
            with self.subTest(field=key), self.assertRaises(ValueError):
                checks.compare(rows)

    def test_stale_inputs_even_when_backends_agree(self):
        for row in self.rows:
            row["pageSha256"] = "different"
        with self.assertRaisesRegex(ValueError, "inputs"):
            checks.compare(self.rows)

    def test_wrong_pixels_and_geometry(self):
        png = checks.REPO / "tests/Switch/evidence/win-x64/smoke-1/OffScreen/screenshot.png"
        with self.assertRaisesRegex(ValueError, "color differs"):
            checks.check_png(png, 320, 240, [(80, 120, bytes.fromhex("db3412"))])
        with self.assertRaisesRegex(ValueError, "layout"):
            checks.check_png(png, 64, 40, [])


if __name__ == "__main__":
    unittest.main()
