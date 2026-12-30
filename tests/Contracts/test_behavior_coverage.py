import sys
import unittest
from collections import Counter
from pathlib import Path

from devtools_coverage import compare_domains

from behavior_coverage import renderer_evidence, direct_tokens, ASSERTIONS, PROFILE, TOKENS, classify, declarations, interface_results, outstanding, read, verify_inventory
from runtime_findings import check


sys.path.insert(0, str(Path(__file__).resolve().parent / "PublicData"))
from compare_observations import compare_released_status
from verify_observation_index import DELIVERY_LIMITATIONS, review
sys.path.pop(0)


class DeclarationReviewTests(unittest.TestCase):
    def test_reviewed_limits_preserve_delivery_counts(self):
        gaps = {key: "proxyOnly" if value == "processTermination" else "eventInjected"
                for key, value in DELIVERY_LIMITATIONS.items()}
        totals = Counter(eventInjected=40, proxyOnly=1)
        result = review(totals, gaps, [])
        self.assertTrue(result["compatibilityAccepted"])
        self.assertFalse(result["nativeCoverageComplete"])
        self.assertEqual(result["deliveryLimitations"], DELIVERY_LIMITATIONS)
        self.assertEqual(Counter(gaps.values()), totals)

    def test_unknown_or_weaker_evidence_requires_review(self):
        for name in ("CefSharp.DevTools.Network.NetworkClient::NewEvent",
                     "CefSharp.DevTools.Inspector.InspectorClient::WorkerScriptLoaded"):
            result = review(Counter(proxyOnly=1), {name: "proxyOnly"}, [])
            self.assertEqual(result["unreviewedDelivery"], [name])
            self.assertFalse(result["compatibilityAccepted"])
        self.assertFalse(review(Counter(pending=1), {}, [])["compatibilityAccepted"])
        with self.assertRaisesRegex(ValueError, "inventory"):
            review(Counter(eventInjected=1), {}, [])

    def test_disposal_difference_blocks_compatibility_independently_of_delivery(self):
        def records(error):
            return [dict(type="CefSharp.Core.UrlRequest", name="Dispose", parameters=["Boolean"],
                         statusAfterRelease=error)]

        for error, accepted in (("NullReferenceException", True), ("ObjectDisposedException", False)):
            differences = []
            compare_released_status(records("NullReferenceException"), records(error), differences)
            result = review(Counter(proxyOnly=1), {"CefSharp.DevTools.Browser.BrowserClient::CrashAsync": "proxyOnly"},
                            differences)
            self.assertTrue(result["declarationsReviewed"])
            self.assertEqual(result["compatibilityAccepted"], accepted)
            if not accepted:
                self.assertEqual(result["behaviorDifferences"][0]["replacement"], error)
        with self.assertRaisesRegex(ValueError, "status error"):
            compare_released_status(records("NullReferenceException"), records(None), [])


def data_shapes(assembly):
    result = {}
    for t in assembly["types"]:
        if not t["visible"]:
            continue
        layout = [flag for flag in t["flags"].split(", ") if flag.endswith("Layout")]
        fields = [(f["name"], f["signature"]["display"], f["flags"], f["defaultValue"])
                  for f in t["fields"] if (layout and "Static" not in f["flags"]) or
                  (f["visible"] and ("Literal" in f["flags"] or f["name"] == "value__"))]
        if layout or fields:
            result[t["name"]] = (layout, fields)
    return result


class EvidenceTests(unittest.TestCase):
    def test_model_comparison_requires_a_change_and_restore(self):
        from behavior_coverage import link_models, link_domains
        for changed, restored in [(False, False), (True, True)]:
            rows = [dict(type="T", property="Flag", before=False, changed=changed, restored=restored)]
            with self.assertRaisesRegex(ValueError, "T::Flag"):
                link_models([], rows, rows)
        for link in (link_models, link_domains):
            with self.assertRaisesRegex(ValueError, "Different"):
                link([], [{"type": "T"}], [{"type": "U"}])

    def test_constant_value_must_match_reference_type_and_bytes(self):
        from behavior_coverage import link_constants
        field = dict(asset="ref/A.dll", name="T::Flag", kind="field", signature="Boolean", behavior="pending",
                     defaultValue={"type": "Boolean", "hex": "01"}, windows={})
        record = dict(file="A", type="T", name="Flag")
        for value in (1, False, "true"):
            with self.assertRaises(ValueError):
                link_constants([field], [dict(record, value=value)])
        link_constants([field], [dict(record, value=True)])
        self.assertEqual("constants.json#/0", field["windows"]["constant"])

    def test_designer_requires_matching_implementation(self):
        from behavior_coverage import link_designer
        owner = "CefSharp.WinForms.ChromiumWebBrowserDesigner"
        result = dict(type=owner, server="Microsoft.DotNet.DesignTools.Server, Version=1.14.0.0", ink=100,
                      hidden=["BackgroundImage", "BackgroundImageLayout", "Text", "Font", "ForeColor"],
                      methods={".ctor": "1", "OnPaintAdornments": "2", "PreFilterProperties": "3"})
        row = dict(name=owner + "::.ctor", asset="ref/CefSharp.WinForms.dll",
                   windows={"loadFailure": "roundtrip.json#/0", "implementation": "CefSharp.WinForms/2"})
        with self.assertRaisesRegex(ValueError, "method mismatch"):
            link_designer([row], result)

    def test_managed_records_require_matching_pairs_and_both_inputs(self):
        from behavior_coverage import link_managed
        ctor = dict(asset="a", kind="method", token="1", name="T::.ctor", behavior="pending",
                    windows={"implementation": "a/1"})
        method = dict(ctor, token="2", name="T::Call", windows={"implementation": "a/2"})
        sample = dict(type="T", method="Call", implementation="a/2", constructor="a/1",
                      direct={}, dispatch={}, active=False)
        pair = [sample, dict(sample, active=True)]
        for observations in ([sample], [dict(sample, method="Other")]):
            with self.assertRaises(ValueError):
                link_managed([ctor, method], observations, observations)
        with self.assertRaises(ValueError):
            link_managed([ctor, method], pair, pair[::-1])
        self.assertEqual(2, link_managed([ctor, method], pair, pair))

    def test_enum_storage_uses_signed_reference_constant_and_named_record(self):
        from behavior_coverage import link_enum_layout
        asset = "ref/CefSharp.dll"
        kind = dict(asset=asset, name="E", kind="type", behavior="pending", windows={})
        storage = dict(kind, name="E::value__", kind="field", signature="Int32", windows={})
        value = dict(storage, name="E::Negative", behavior="enum value tested",
                     defaultValue=dict(type="Int32", hex="FFFFFFFF"), windows=dict(records=["roundtrip.json#/0"]))
        sample = dict(file="CefSharp", type="E", field="Negative", status="enum")
        rows = [kind, storage, value]
        for change in [dict(encoded="4294967295"), dict(file="Other"), dict(field="Other")]:
            with self.assertRaises(ValueError):
                link_enum_layout(rows, [sample | change])
        self.assertEqual(1, link_enum_layout(rows, [dict(sample, encoded="-1")]))
        for row in (kind, storage):
            self.assertEqual(["roundtrip.json#/0"], row["windows"]["enumValues"])

    def test_protocol_link_distinguishes_same_token_in_other_assets(self):
        from behavior_coverage import link_protocol
        core = "ref/CefSharp.Core.dll"
        method = dict(name="A::Call", kind="method", token="1")
        observed = dict(method, asset=core, behavior="proxy only")
        pending = dict(method, asset="ref/CefSharp.dll", behavior="pending", windows={"static": "no path observed"})
        public = dict(commit="abc", references={core: "hash"}, declarations=[pending, observed])
        entry = dict(method, protocol="observed", hosts=["OffScreen"])
        domains = dict(commit="abc", reference="stale", domains={"A": [entry]})
        with self.assertRaisesRegex(ValueError, "reference"):
            link_protocol(public, domains)
        domains["reference"] = "hash"
        link_protocol(public, domains)
        self.assertEqual("OffScreen protocol observed", observed["behavior"])
        self.assertEqual("pending", pending["behavior"])
        self.assertIn("unconfirmed", pending["reason"])
        self.assertEqual({"OffScreen protocol observed": 1, "pending": 1}, public["methodEvidence"])

    def test_constructor_requires_matching_type_record_and_signature(self):
        from behavior_coverage import public_paths
        asset = "ref/CefSharp.Core.dll"
        model = dict(asset=asset, token="1", referenceSha256="hash", name="A", kind="type", group="DevTools",
                     signature="A", static="non-method", sample="JSON round trip", records=["roundtrip.json#/1"])
        ctor = dict(asset=asset, token="2", referenceSha256="hash", name="A::.ctor", kind="method", group="DevTools",
                    signature="20 Void () genericArity=0", implementation="CefSharp.Core/3", static="no path observed",
                    invocation=dict(operation="construct", record="roundtrip.json#/1"))
        graph = dict(commit="abc", rid="win-x64", unmatched=[], declarations=[model, ctor])
        members = {(asset, "1"): model, (asset, "2"): ctor}
        self.assertEqual(2, len(public_paths(graph, "abc", members)))
        ctor["invocation"]["record"] = "roundtrip.json#/2"
        with self.assertRaisesRegex(ValueError, "invocation record"):
            public_paths(graph, "abc", members)
        ctor["signature"] = "20 Void (Int32) genericArity=0"
        with self.assertRaisesRegex(ValueError, "constructor"):
            public_paths(graph, "abc", members)

    def test_windows_graph_binds_each_sample_to_the_exact_reference(self):
        from behavior_coverage import public_paths
        row = dict(asset="ref/CefSharp.dll", token="1", referenceSha256="hash", name="A::Get",
                   kind="method", group="extensions", signature="int()", static="no path observed")
        members = {(row["asset"], row["token"]): row}
        data = dict(commit="abc", rid="win-x64", unmatched=[], declarations=[row])
        self.assertEqual({"static": "no path observed"}, public_paths(data, "abc", members)[row["asset"], "1"])
        for patch in (dict(commit="other"), dict(rid="linux-x64"), dict(unmatched=["caller"]),
                      dict(declarations=[row, row]), dict(declarations=[]),
                      dict(declarations=[dict(row, signature="void()")]),
                      dict(declarations=[dict(row, referenceSha256="other")])):
            with self.subTest(patch=patch), self.assertRaises(ValueError):
                public_paths({**data, **patch}, "abc", members)


    def test_serialized_property_requires_its_own_accessors(self):
        from behavior_coverage import public_paths
        prop = dict(asset="ref/a.dll", token="p", name="A::Name", kind="property", group="DevTools",
                    referenceSha256="sha", signature="string", accessors=["g"])
        get = dict(prop, token="g", name="A::get_Name", kind="method", accessorOf="p")
        members = {(r["asset"], r["token"]): r for r in (prop, get)}
        evidence = dict(key="name", record="roundtrip.json#/5")
        rows = [dict(prop, serialization=dict(evidence, complete=True, observed=["g"])),
                dict(get, serialization=dict(evidence, operation="getter"))]
        graph = dict(commit="test", rid="win-x64", unmatched=[], declarations=rows)
        self.assertEqual(2, len(public_paths(graph, "test", members)))
        for patch in (dict(key="other"), dict(record="roundtrip.json#/7"), dict(operation="setter")):
            rows[1]["serialization"] = {**evidence, "operation": "getter", **patch}
            with self.assertRaises(ValueError):
                public_paths(graph, "test", members)

    def test_domain_observations_reject_wrong_token_and_duplicate_response(self):
        from devtools_coverage import verify_operations
        expected = {"A.Page.Client::GetAsync": ("token", "method"), "A.Page.Client::Ready": ("event", "event")}
        method = dict(type="A.Page.Client", name="GetAsync", id=1, token="token")
        event = dict(type="A.Page.Client", name="Ready", command="Page.ready", token="event")
        verify_operations("test", [method, event], expected)
        for rows in ([method], [method, event, method], [dict(method, token="event"), event],
                     [method, dict(event, command="Network.ready")]):
            with self.assertRaises(ValueError):
                verify_operations("test", rows, expected)

    def test_direct_findings_follow_host(self):
        sources = {rid: (dict(rid=rid, direct=[token + " method"]), None)
                   for rid, token in (("win-x64", "1"), ("linux-x64", "2"))}
        self.assertEqual({"2"}, direct_tokens(sources, "linux-x64"))
        sources["linux-x64"] = sources["win-x64"]
        with self.assertRaises(ValueError):
            direct_tokens(sources, "linux-x64")

    def test_platform_and_overload_evidence(self):
        row = dict(interface="CefSharp.IBrowserHost", asset="ref/CefSharp.dll",
                   name="CefSharp.IBrowserHost::SendKeyEvent", token="0x06000195", cases=[])
        claims = {"host.winmessage", "input.messages"}
        self.assertEqual("verified", classify(row, "WPF", claims, set(), {})[0])
        for rid in ("linux-x64", "osx-arm64"):
            self.assertEqual("verified", classify(row, ".NET 8 OffScreen", claims, set(), {}, rid)[0])
            with self.assertRaisesRegex(ValueError, "message sequence"):
                classify(row, ".NET 8 OffScreen", {"host.winmessage"}, set(), {}, rid)
        row["token"] = "0x06000194"
        with self.assertRaisesRegex(ValueError, "input.keyEvent"):
            classify(row, "WPF", claims, set(), {})
        row.update(name="CefSharp.IBrowserHost::AddWordToDictionary", token="test")
        for host, state in (("WPF", "verified"), ("WinForms", "partial")):
            self.assertEqual(state, classify(row, host, {"host.dictionary.noSelection"}, set(),
                                             {"dictionary": ["cefwpfword"], "officialDictionary": ["cefwpfword"]})[0])

    def test_detachment_requires_live_observer(self):
        row = dict(interface="CefSharp.Callback.IDevToolsMessageObserver", asset="ref/CefSharp.dll",
                   token="0x0600076f", name="CefSharp.Callback.IDevToolsMessageObserver::OnDevToolsAgentDetached", cases=[])
        with self.assertRaisesRegex(ValueError, "devtools.detach"):
            classify(row, "WinForms", {"registration.unregister", "devtools.events"}, set(), {})

    def test_managed_renderer_requires_its_own_process_and_release(self):
        row = dict(browser=1, parent=7, renderer=8, events=["webkit", "created", "execute", "exception", "released", "recreated"])
        observed = dict(pid=8, browser=1, initialized=1, sameThread=True, expired=True, failed=True, error=dict(LineNumber=7))
        row["observations"] = [dict(observed, frame="a", count=0), dict(observed, frame="b", previous="a", count=1)]
        run = dict(backend="console", process=dict(renderer={".NET 8 OffScreen": row}))
        renderer_evidence(run)
        row["parent"] = 8
        with self.assertRaisesRegex(ValueError, "Invalid custom renderer"):
            renderer_evidence(run)
        row["parent"] = 7
        row["events"].remove("released")
        with self.assertRaisesRegex(ValueError, "Invalid custom renderer"):
            renderer_evidence(run)
        with self.assertRaisesRegex(ValueError, "renderer.execute"):
            classify(dict(asset="ref/CefSharp.dll", interface="CefSharp.RenderProcess.IV8Context", token="0x0600051a"),
                     "WPF", {"renderer.context", "renderer.handler"}, set(), {})

    def test_frame_transition_requires_main_and_child_evidence(self):
        for i, name in enumerate(("OnFrameAttached", "OnFrameCreated", "OnFrameDetached", "OnMainFrameChanged")):
            row = dict(asset="ref/CefSharp.dll", name="CefSharp.IFrameHandler::" + name,
                       token=f"0x060001{0x24+i:02x}", interface="CefSharp.IFrameHandler", cases=[])
            with self.subTest(method=name), self.assertRaisesRegex(ValueError, "frame.transition"):
                classify(row, "WPF", {"frame.lifecycle", "frame.post"}, set(), {})

    def test_macos_source_requires_viewer(self):
        row = dict(asset="ref/CefSharp.dll", name="CefSharp.IFrame::ViewSource", token="0x06000243",
                   interface="CefSharp.IFrame", cases=[])
        with self.assertRaisesRegex(ValueError, "frame.source"):
            classify(row, ".NET 8 OffScreen", {"frame.content"}, set(), {}, "osx-arm64")
        self.assertEqual(("verified", "frame.source"),
                         classify(row, ".NET 8 OffScreen", {"frame.source"}, set(), {}, "osx-arm64"))

    def test_frame_effects_require_independent_evidence(self):
        for token, method, assertion in (("06000248", "LoadRequest", "frame.post"),
                                         ("0600023e", "Cut", "frame.clipboard"),
                                         ("06000243", "ViewSource", "frame.source"),
                                         ("170000d8", "IsFocused", "frame.focus")):
            row = dict(asset="ref/CefSharp.dll", name="CefSharp.IFrame::" + method,
                       token="0x" + token, interface="CefSharp.IFrame", cases=[])
            with self.subTest(method=method), self.assertRaisesRegex(ValueError, assertion):
                classify(row, "WinForms", {"frame.content", "frame.edit"}, set(), {})

    def test_redirect_does_not_prove_protocol_dispatch(self):
        row = dict(asset="ref/CefSharp.dll", name="CefSharp.IResourceRequestHandler::OnProtocolExecution",
                   token="0x06000156", interface="CefSharp.IResourceRequestHandler", cases=[])
        with self.assertRaisesRegex(ValueError, "network.protocol"):
            classify(row, "WinForms", {"network.request"}, set(), {})

    def test_lifetime_evidence_is_host_specific(self):
        for name, assertion in (("ILifeSpanHandler::DoClose", "popup.lifecycle"),
                                ("IPopupFeatures::X", "popup.lifecycle"), ("IBrowserHost::IsDisposed", "browser.close")):
            row = dict(asset="ref/CefSharp.dll", name="CefSharp." + name, token="test",
                       interface="CefSharp." + name.split("::")[0], cases=[])
            for host in ("WinForms", "WPF", "Desktop OffScreen", ".NET 8 OffScreen"):
                with self.assertRaisesRegex(ValueError, assertion):
                    classify(row, host, [], set(), {})
                self.assertEqual(("verified", assertion), classify(row, host, [assertion], set(), {}))

    def test_interface_requires_applicable_evidence(self):
        hosts = {"win-x64 WPF": {"assertions": []}, "win-x64 WinForms": {"assertions": ["forms.control"]}}
        rows = [dict(hosts={h: dict(state=s) for h, s in zip(hosts, states)})
                for states in [("verified", "inapplicable"), ("partial", "inapplicable")]]
        self.assertEqual({"win-x64 WPF": "incomplete", "win-x64 WinForms": "inapplicable"},
                         interface_results("sample", rows, hosts))
        self.assertEqual({"win-x64 WPF": "inapplicable", "win-x64 WinForms": "verified"},
                         interface_results("CefSharp.WinForms.IWinFormsWebBrowser", [], hosts))
        self.assertEqual({"win-x64 WPF": "incomplete", "win-x64 WinForms": "inapplicable"},
                         interface_results("CefSharp.Wpf.HwndHost.IWpfWebBrowser", [], hosts))
        self.assertEqual({"incomplete"}, set(interface_results("CefSharp.IRegistration", [], hosts).values()))

    def test_rejects_stale_reference_metadata(self):
        row = dict(asset="ref/a.dll", token="1", referenceSha256="digest", signature="void()", defaultValue=None)
        expected = {("ref/a.dll", "1"): row}
        for rows in ([], [row, row], [dict(row, referenceSha256="other")], [dict(row, signature="int()")],
                     [dict(row, defaultValue=1)]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                verify_inventory("test", dict(version=PROFILE.name, members=rows), expected)

    def test_locked_data_declarations(self):
        assets = read(PROFILE / "api.json")["assemblies"]
        references = {a["asset"]["path"].split("/")[-1]: a for a in assets if a["asset"]["role"] == "reference"}
        implementations = [a for a in assets if a["asset"]["role"] == "implementation"]
        self.assertEqual(5, len(implementations))
        for assembly in implementations:
            name = assembly["asset"]["path"].split("/")[-1]
            with self.subTest(name=name):
                expected = data_shapes(references[name])
                self.assertTrue(expected)
                self.assertEqual(expected, data_shapes(assembly))

    def test_public_inventory_rejects_duplicate_tokens(self):
        row = dict(asset="CefSharp.dll", token="0x06000001", referenceSha256="hash",
                   group="extensions", callers=["consumer"], implementations=[])
        with self.assertRaisesRegex(ValueError, "0x06000001"):
            declarations(dict(members=[row, row]), dict(members=[]))

    def test_explicit_window_configuration_needs_creation_guard_on_unix(self):
        for token in ("0x06000369", "0x0600036a", "0x0600036b"):
            row = dict(interface="CefSharp.IWindowInfo", asset="ref/CefSharp.dll", token=token,
                       name="CefSharp.IWindowInfo::SetAs" + ("Popup" if token.endswith("b") else "Child"), cases=[])
            for rid in ("linux-x64", "osx-arm64"):
                with self.assertRaisesRegex(ValueError, "portable window"):
                    classify(row, "OffScreen", {"host.windows"}, set(), {}, rid)
                claims = {"host.windows", "host.explicitBounds"}
                self.assertEqual("verified", classify(row, "OffScreen", claims, set(), {}, rid)[0])

    def test_texture_requires_accelerated_delivery(self):
        row = dict(interface="CefSharp.OffScreen.IRenderHandler", asset="ref/CefSharp.OffScreen.dll",
                   token="test", name="CefSharp.OffScreen.IRenderHandler::OnAcceleratedPaint", cases=[])
        for mode, expected in [("texture:Bgra8888", "verified"), ("cpu", "pending"), ("unsupported", "pending")]:
            evidence = dict(texture=mode, officialTextures={"texture": "texture:Bgra8888"})
            self.assertEqual(expected, classify(row, "Desktop OffScreen", [], set(), evidence)[0])
        for rid in ("linux-x64", "osx-arm64"):
            with self.assertRaisesRegex(ValueError, "D3D11"):
                classify(row, "OffScreen", [], set(), dict(texture="unsupported"), rid)
            self.assertEqual("inapplicable", classify(row, "OffScreen", ["render.textureContract"], set(),
                                                     dict(texture="unsupported"), rid)[0])
        row.update(interface="CefSharp.Wpf.IRenderHandler", name="CefSharp.Wpf.IRenderHandler::OnAcceleratedPaint",
                   asset="ref/CefSharp.Wpf.dll")
        evidence = dict(texture="texture:Bgra8888", officialTextures={"texture": "texture:Bgra8888"})
        self.assertEqual("pending", classify(row, "WPF", [], set(), evidence)[0])
        evidence["wpfTexture"] = "texture:Rgba8888"
        self.assertEqual("pending", classify(row, "WPF", [], set(), evidence)[0])
        evidence["officialTextures"]["wpfTexture"] = "texture:Rgba8888"
        self.assertEqual("verified", classify(row, "WPF", [], set(), evidence)[0])

    def test_control_identity_requires_each_host(self):
        row = dict(interface="CefSharp.IWebBrowser", asset="ref/CefSharp.dll", token="test",
                   name="CefSharp.IWebBrowser::TryGetBrowserCoreById", cases=[])
        for host in ("WinForms", "WPF", "Desktop OffScreen", ".NET 8 OffScreen"):
            with self.subTest(host=host), self.assertRaisesRegex(ValueError, "control identity"):
                classify(row, host, ["control.lifetime"], set(), {})
            self.assertEqual("verified", classify(row, host, ["control.identity"], set(), {})[0])

    def test_control_host_evidence(self):
        row = dict(interface="CefSharp.WinForms.IWinFormsChromiumWebBrowser", asset="ref/CefSharp.WinForms.dll",
                   token="0x14000001", name="CefSharp.WinForms.IWinFormsChromiumWebBrowser::TitleChanged", cases=[])
        with self.assertRaisesRegex(ValueError, "forms.control"):
            classify(row, "WinForms", ["wpf.control"], set(), {})
        self.assertEqual("verified", classify(row, "WinForms", ["forms.control"], set(), {})[0])
        self.assertEqual("inapplicable", classify(row, "WPF", ["forms.control"], set(), {})[0])

    def test_outstanding_preserves_overloads_and_reasons(self):
        rows = [dict(asset="a", token=str(i), name="browser::Load", signature=str(i),
                     hosts={"WPF": dict(state=state, reason="case")})
                for i, state in enumerate(["missing", "pending", "partial", "verified", "inapplicable"])]
        result = outstanding(dict(hosts={"WPF": {}}, members=rows))
        self.assertEqual(["0", "1", "2"], [item["signature"] for item in result["WPF"]])
        self.assertTrue(all(item["reason"] == "case" for item in result["WPF"]))

    def test_desktop_upload_requires_own_observation(self):
        row = dict(interface="CefSharp.IResponse", name="CefSharp.IResponse::GetHeaderByName",
                   asset="ref/CefSharp.dll", token="0x0600030a")
        with self.assertRaisesRegex(ValueError, "upload"):
            classify(row, "WinForms", {"resource.response"}, set(), {})
        self.assertEqual(("verified", "request.upload"), classify(row, "WinForms", {"request.upload"}, set(), {}))

    def test_frame_rate_requires_both_accessors(self):
        row = dict(interface="CefSharp.IBrowserHost", asset="ref/CefSharp.dll", token="0x17000085",
                   accessors=["0x060001a5"])
        with self.assertRaisesRegex(ValueError, "frame rate"):
            classify(row, "WPF", {"host.rate"}, set(), {})
        row["accessors"].append("0x060001a6")
        self.assertEqual(("verified", "host.rate"), classify(row, "WPF", {"host.rate"}, set(), {}))

    def test_event_tokens_are_local_to_assembly(self):
        row = dict(interface="CefSharp.DevTools.IDevToolsClient", asset="ref/CefSharp.Core.dll", token="0x14000004",
                   accessors=["0x0600016d", "0x0600016e"])
        self.assertEqual(("verified", "devtools.events"), classify(row, "WPF", {"devtools.events"}, set(), {}))
        row.update(interface="CefSharp.IChromiumWebBrowserBase", asset="ref/CefSharp.dll")
        with self.assertRaisesRegex(ValueError, "accessor"):
            classify(row, "WPF", {"control.navigation"}, set(), {})

    def test_control_event_needs_live_and_detached_observations(self):
        row = dict(interface="CefSharp.IChromiumWebBrowserBase", asset="ref/CefSharp.dll", token="0x14000002",
                   accessors=["0x060001e8", "0x060001e9"])
        with self.assertRaisesRegex(ValueError, "detachment"):
            classify(row, "WPF", {"control.event.StatusMessage.received"}, set(), {})

    def test_tooltip_requires_the_control_specific_observation(self):
        row = dict(interface="CefSharp.IDisplayHandler", asset="ref/CefSharp.dll",
                   token="0x06000118", name="CefSharp.IDisplayHandler::OnTooltipChanged")
        hwnd = {"control.WinForms.nativeTooltip", "control.display"}
        with self.assertRaisesRegex(ValueError, "OSR tooltip"):
            classify(row, "WPF", hwnd, set(), {})
        with self.assertRaisesRegex(ValueError, "HWND hover"):
            classify(row, "WinForms", {"control.tooltip", "control.display"}, set(), {})
        self.assertEqual("verified", classify(row, "WinForms", hwnd, set(), {})[0])

    def test_wpf_zoom_requires_both_accessors(self):
        row = dict(interface="CefSharp.Wpf.IWpfChromiumWebBrowser", asset="ref/CefSharp.Wpf.dll",
                   token="0x17000050", name="CefSharp.Wpf.IWpfChromiumWebBrowser::ZoomLevel", accessors=["0x060000e3"])
        with self.assertRaisesRegex(ValueError, "accessors"):
            classify(row, "WPF", {"wpf.commands"}, set(), {})
        row["accessors"].append("0x060000e4")
        self.assertEqual("verified", classify(row, "WPF", {"wpf.commands"}, set(), {})[0])

    def test_print_requires_host_dialog_cancellation(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::Print",
                   token="0x0600018c", asset="ref/CefSharp.dll")
        with self.assertRaisesRegex(ValueError, "Missing"):
            classify(row, "WPF", {"wpf.print"}, set(), {})
        for rid in ("win-x64", "linux-x64", "osx-arm64"):
            status, _ = classify(row, ".NET 8 OffScreen", {"print.windows"}, set(), {}, rid)
            self.assertEqual("verified" if rid == "win-x64" else "pending", status)

            status, _ = classify(row, ".NET 8 OffScreen", {"print.windows"}, set(), {"printPanel": "cancelled"}, rid)
            self.assertEqual("pending" if rid == "linux-x64" else "verified", status)

    def test_remove_assertion(self):
        self.assertEqual(501, len(TOKENS))
        for token, assertion in TOKENS.items():
            row = dict(interface="CefSharp.IValue", asset="ref/CefSharp.dll", token=token)
            with self.subTest(token=token), self.assertRaisesRegex(ValueError, "Missing"):
                classify(row, "WPF", set(ASSERTIONS) - {assertion}, set(), {})

    def test_domain_coverage_requires_protocol_evidence(self):
        report = dict(commit="test", hosts={"win-x64 Desktop OffScreen": dict(assertions=["devtools.events"])})
        with self.assertRaisesRegex(ValueError, "Desktop OffScreen"):
            compare_domains(PROFILE, report)
        report["hosts"]["win-x64 Desktop OffScreen"]["assertions"].append("devtools.domains")
        with self.assertRaisesRegex(ValueError, "protocol operations"):
            compare_domains(PROFILE, report)
        from devtools_coverage import OBSERVED, declarations as domain_declarations
        assembly = next(a for a in read(PROFILE / "api.json")["assemblies"]
                        if a["asset"]["role"] == "implementation" and a["asset"]["path"].endswith("/CefSharp.Core.dll"))
        operations = []
        for token, (name, kind, _) in domain_declarations(assembly):
            owner, _, member = name.partition("::")
            domain = owner.split(".")[-2]
            if member not in OBSERVED.get(domain, ()) or owner != f"CefSharp.DevTools.{domain}.{domain}Client":
                continue
            row = dict(type=owner, name=member, token=token)
            if kind == "event":
                operations.append(dict(row, command=domain + "." + member[0].lower() + member[1:]))
            else:
                for _ in range(2 if member in ("EvaluateAsync", "SetDiscoverTargetsAsync") else 1):
                    operations.append(dict(row, id=len(operations) + 1))
        report["officialProbes"] = dict(domains=operations)
        with self.assertRaisesRegex(ValueError, "Desktop OffScreen"):
            compare_domains(PROFILE, report)
        report["hosts"]["win-x64 Desktop OffScreen"]["probes"] = dict(domains=operations)
        domains = compare_domains(PROFILE, report)["domains"]
        self.assertEqual(13240, sum(map(len, domains.values())))
        self.assertTrue(all(row["protocol"] == "pending" for row in domains["WebAuthn"]))
        self.assertEqual({"pending", "observed"}, {row["protocol"] for row in domains["Page"]})

    def test_unregistered_or_stale(self):
        expected = read(PROFILE / "runtime-method-gaps.json")
        for key in ("direct", "unmatched"):
            changes = [[*expected[key], "unknown gap"]]
            if expected[key]:
                changes.append(expected[key][1:])
            for change in changes:
                with self.subTest(key=key), self.assertRaises(ValueError):
                    check({**expected, key: change}, expected)

    def test_touch_evidence_is_host_specific(self):
        row = dict(interface="CefSharp.IBrowserHost", asset="ref/CefSharp.dll", token="0x06000198",
                   name="CefSharp.IBrowserHost::SendTouchEvent", cases=[])
        with self.assertRaisesRegex(ValueError, "input.touch"):
            classify(row, "WPF", [], set(), {})
        for host in ("WinForms", ".NET 8 OffScreen"):
            with self.assertRaisesRegex(ValueError, "input.touchSequence"):
                classify(row, host, ["input.touch"], set(), {})
            self.assertEqual("verified", classify(row, host, ["input.touchSequence"], set(), {})[0])

    def test_process_callbacks_require_evidence(self):
        row = dict(interface="CefSharp.IBrowserProcessHandler", asset="ref/CefSharp.dll",
                   token="0x06000108", name="CefSharp.IBrowserProcessHandler::OnScheduleMessagePumpWork", cases=[])
        with self.assertRaisesRegex(ValueError, "process.schedule"):
            classify(row, "WPF", [], set(), {})
        with self.assertRaisesRegex(ValueError, "process.schedule"):
            classify(row, ".NET 8 OffScreen", [], set(), {})
        self.assertEqual("verified", classify(row, ".NET 8 OffScreen", ["process.schedule"], set(), {})[0])

    def test_devtools_client_requires_core_asset(self):
        row = dict(interface="CefSharp.DevTools.IDevToolsClient", asset="ref/CefSharp.Core.dll", token="0x06000173",
                   name="CefSharp.DevTools.IDevToolsClient::ExecuteDevToolsMethodAsync", cases=[])
        with self.assertRaisesRegex(ValueError, "devtools.events"):
            classify(row, "WinForms", [], set(), {})
        self.assertEqual("verified", classify(row, "WinForms", ["devtools.events"], set(), {})[0])
        self.assertEqual("pending", classify(dict(row, asset="ref/CefSharp.dll"), "WinForms", ["devtools.events"], set(), {})[0])

    def test_binding_event_needs_unsubscribe(self):
        row = dict(interface="CefSharp.IJavascriptObjectRepository", asset="ref/CefSharp.dll", token="0x14000007",
                   accessors=["0x06000268"])
        with self.assertRaisesRegex(ValueError, "accessor"):
            classify(row, "WPF", set(ASSERTIONS), set(), {})

    def test_incomplete_property(self):
        row = dict(interface="CefSharp.IValue", asset="ref/CefSharp.dll", token="0x17000113",
                   accessors=["getter", "setter"])
        with self.assertRaisesRegex(ValueError, "accessor"):
            classify(row, "WPF", set(ASSERTIONS), set(), {})

    def test_settings_require_both_accessors_and_effects(self):
        row = dict(interface="CefSharp.IBrowserSettings", name="CefSharp.IBrowserSettings::ImageLoading",
                   asset="ref/CefSharp.dll", token="0x17000099", accessors=["getter", "setter"], cases=[])
        row["accessors"] = ["0x060001cd", "0x060001ce"]
        claims = ["settings.roundtrip", "settings.effects"]
        evidence = {"settings": {"ImageLoading": "requests"}}
        for host in ("WPF", "WinForms", ".NET 8 OffScreen", "Desktop OffScreen"):
            self.assertEqual("partial", classify(row, host, claims, set(), {})[0])
            self.assertEqual("verified", classify(row, host, claims, set(), evidence)[0])
            with self.assertRaisesRegex(ValueError, "accessor"):
                classify(dict(row, accessors=list(reversed(row["accessors"]))), host, claims, set(), evidence)
            with self.assertRaisesRegex(ValueError, "accessor"):
                classify(row, host, [], set(), evidence)
            with self.assertRaisesRegex(ValueError, "accessor"):
                classify(dict(row, token="0x17000098"), host, claims, set(), evidence)
        self.assertEqual("pending", classify(dict(row, accessors=["getter"]), "WPF", claims, set(), evidence)[0])

    def test_wpf_virtual_keyboard_dispatch_uses_common_interface(self):
        row = dict(interface="CefSharp.Internals.IRenderWebBrowser", asset="ref/CefSharp.dll", token="0x060005df",
                   name="CefSharp.Internals.IRenderWebBrowser::OnVirtualKeyboardRequested", cases=[])
        self.assertEqual("verified", classify(row, "WPF", {"wpf.hooks"}, set(), {})[0])
        with self.assertRaisesRegex(ValueError, "keyboard callback"):
            classify(row, "WPF", {"render.external"}, set(), {})

    def test_windowless_rendering_needs_host_specific_effects(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::WasHidden",
                   asset="ref/CefSharp.dll", token="0x060001a1", cases=[])
        self.assertEqual("inapplicable", classify(row, "WinForms", [], set(), {})[0])
        for host, own, other in (("WPF", "wpf", "render"), ("Desktop OffScreen", "render", "wpf")):
            with self.assertRaisesRegex(ValueError, "visibility"):
                classify(row, host, {other + ".visibility"}, set(), {})
            self.assertEqual("verified", classify(row, host, {own + ".visibility"}, set(), {})[0])
        row.update(interface="CefSharp.Wpf.IRenderHandler", name="CefSharp.Wpf.IRenderHandler::OnPaint",
                   asset="ref/CefSharp.Wpf.dll", token="0x060000d0")
        with self.assertRaisesRegex(ValueError, "wpf.external"):
            classify(row, "WPF", {"render.external", "wpf.hooks"}, set(), {})

    def test_drag_image_needs_source_and_cannot_use_a_drop(self):
        row = dict(interface="CefSharp.IImage", name="CefSharp.IImage::RemoveRepresentation",
                   asset="ref/CefSharp.dll", token="0x0600025e", cases=[])
        for host in ("WPF", "Desktop OffScreen", ".NET 8 OffScreen"):
            with self.assertRaisesRegex(ValueError, "drag.source"):
                classify(row, host, {"drag.target"}, set(), {})
            self.assertEqual("verified", classify(row, host, {"drag.source"}, set(), {})[0])
        self.assertEqual("pending", classify(row, "WinForms", {"drag.source"}, set(), {})[0])

        with self.assertRaisesRegex(ValueError, "native image consumer"):
            classify(row, "WinForms", {"forms.imageTransfer"}, set(), {})
        self.assertEqual("verified", classify(row, "WinForms", {"forms.imageTransfer", "drag.ole"}, set(), {})[0])

    def test_drag_enter_requires_host_specific_delivery(self):
        row = dict(interface="CefSharp.IDragHandler", name="CefSharp.IDragHandler::OnDragEnter",
                   asset="ref/CefSharp.dll", token="0x0600011e", cases=[])
        for host, claim, other in (("WinForms", "drag.ole", "drag.enter"), ("WPF", "drag.enter", "drag.ole"),
                                   ("OffScreen", "drag.enter", "drag.ole")):
            with self.assertRaises(ValueError):
                classify(row, host, {"drag.regions", "drag.target", other}, set(), {})
            self.assertEqual(("verified", claim), classify(row, host, {claim}, set(), {}))

    def test_stream_error_requires_paired_disconnect_and_recovery_on_this_control(self):
        row = dict(interface="CefSharp.IAudioHandler", name="CefSharp.IAudioHandler::OnAudioStreamError",
                   asset="ref/CefSharp.dll", token="0x06000106", cases=[])
        probes = dict(audioDisconnects=["WPF", "OffScreen"], officialDisconnects=["OffScreen"])
        with self.assertRaisesRegex(ValueError, "recovery"):
            classify(row, "Desktop OffScreen", set(), set(), probes)
        for host, state in (("WPF", "pending"), ("WinForms", "pending"), (".NET 8 OffScreen", "verified")):
            self.assertEqual(state, classify(row, host, {"audio.stream"}, set(), probes)[0])

    def test_handler_assignment_does_not_establish_audio_or_region_delivery(self):
        for interface, method, token, claim in (
                ("IAudioHandler", "OnAudioStreamPacket", "0x06000104", "audio.stream"),
                ("IDragHandler", "OnDraggableRegionsChanged", "0x0600011f", "drag.regions")):
            row = dict(interface="CefSharp." + interface, name=f"CefSharp.{interface}::{method}",
                       asset="ref/CefSharp.dll", token=token, cases=[])
            with self.assertRaises(ValueError):
                classify(row, "WinForms", {"control.handlerReplacement"}, set(), {})
            self.assertEqual("verified", classify(row, "WinForms", {claim}, set(), {})[0])

    def test_accessibility_requires_movement_beyond_tree_disposal(self):
        row = dict(interface="CefSharp.IAccessibilityHandler", name="CefSharp.IAccessibilityHandler::OnAccessibilityLocationChange",
                   asset="ref/CefSharp.dll", token="0x06000100", cases=[])
        with self.assertRaisesRegex(ValueError, "accessibility changes"):
            classify(row, "WPF", {"value.disposed"}, set(), {})
        self.assertEqual("inapplicable", classify(row, "WinForms", set(), set(), {})[0])
        self.assertEqual("verified", classify(row, "WPF", {"accessibility.changes", "value.disposed"}, set(), {})[0])

    def test_move_notification_needs_actual_popup_dismissal(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::NotifyMoveOrResizeStarted",
                   asset="ref/CefSharp.dll", token="0x0600018a", cases=[])
        with self.assertRaisesRegex(ValueError, "dismissal"):
            classify(row, "WPF", {"host.notifications", "wpf.hooks"}, set(), {})
        for rid, state in (("win-x64", "verified"), ("linux-x64", "verified"), ("osx-arm64", "inapplicable")):
            self.assertEqual(state, classify(row, ".NET 8 OffScreen", {"host.notifications", "render.popup"}, set(), {}, rid)[0])

        with self.assertRaisesRegex(ValueError, "native dropdown"):
            classify(row, "WinForms", {"host.notifications", "render.popup"}, set(), {})
        self.assertEqual("verified", classify(row, "WinForms", {"host.notifications", "forms.popup"}, set(), {})[0])

    def test_native_accessibility_requires_windows_tree(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::SetAccessibilityState",
                   asset="ref/CefSharp.dll", token="test", cases=[])
        with self.assertRaisesRegex(ValueError, "native accessibility"):
            classify(row, "WinForms", {"accessibility.changes", "value.disposed"}, set(), {})
        self.assertEqual("verified", classify(row, "WinForms", {"forms.accessibility"}, set(), {})[0])

    def test_spelling_requires_a_marked_word_on_both_sides(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::ReplaceMisspelling",
                   asset="ref/CefSharp.dll", token="test", cases=[])
        claims = {"host.dictionary.checked", "host.dictionary.noSelection"}
        for actual, baseline, state in (("corrected", "corrected", "verified"), ("unmarked", "corrected", "partial"),
                                        ("corrected", "unmarked", "partial")):
            probes = dict(spelling={"OffScreen": actual}, officialSpelling={"OffScreen": baseline})
            self.assertEqual(state, classify(row, ".NET 8 OffScreen", claims, set(), probes)[0])

    def test_chrome_command_needs_a_windowed_positive_case(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::ExecuteChromeCommand",
                   asset="ref/CefSharp.dll", token="0x060001aa", cases=[])
        with self.assertRaisesRegex(ValueError, "enabled Chrome"):
            classify(row, "WinForms", {"host.commands"}, set(), {})
        with self.assertRaisesRegex(ValueError, "windowless Alloy"):
            classify(row, "WPF", {"host.commands", "host.zoomCommand"}, set(), {})
        self.assertEqual("verified", classify(row, "WinForms", {"host.commands", "host.chromeZoom"}, set(), {})[0])

    def test_unverified_is_not_inapplicable(self):
        row = dict(interface="CefSharp.IBrowserHost", name="CefSharp.IBrowserHost::DragTargetDragEnter",
                   asset="ref/CefSharp.dll", token="0x0600017a", cases=[])
        self.assertEqual("missing", classify(row, "WinForms", [], {row["token"]}, {})[0])
        self.assertEqual("inapplicable", classify(row, "WinForms", {"forms.control"}, set(), {})[0])
        self.assertEqual("pending", classify(row, "WinForms", [], set(), {})[0])


if __name__ == "__main__":
    unittest.main()
