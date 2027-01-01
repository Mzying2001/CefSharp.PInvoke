"""Aggregate evidence from a single CI checkout. Only observed assertions receive credit."""
from collections import Counter
import json
from pathlib import Path
import sys

import devtools_coverage
from member_inventory import read, reference_rows, require
from runtime_findings import check

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "eng/pinvoke"))
from shared_offscreen import compare, settings_by_host, validate_contracts, SETTINGS, VERSIONS

PROFILE = ROOT / "contracts" / VERSIONS["contractProfile"]
ASSERTIONS = {
    "browser.back": ("0600015c",),
    "browser.forward": ("0600015e",),
    "browser.close": ("06000160",),
    "browser.reload": ("06000161",),
    "browser.stop": ("06000162",),
    "browser.canBack": ("1700007a",),
    "browser.canForward": ("1700007b",),
    "browser.loading": ("1700007c",),
    "browser.focused": ("17000081",),
    "request.mutable": ("060002bc", "060002bd", "060002c0", "060002c2", "170000ef", "170000f0", "170000f1",
                        "170000f2", "060002c8", "170000f3", "170000f4", "170000f5", "170000f6", "060002d4",
                        "060002df", "060002e0", "060002e1", "170000f7", "170000f8", "170000f9", "170000fa",
                        "170000fb", "170000fd", "170000fe", "17000101", "17000102"),
    "request.wrappers": ("060002c4", "060002cc", "060002e2", "170000fc", "170000ff", "17000100"),
    "cookies.callbacks": ("17000009", "1700000a", "17000016"),
    "drag.reset": ("06000237",),
    "drag.payload": ("0600021b", "06000236", "06000238", "06000239", "170000c5", "170000c6", "170000c7",
                     "170000c8", "170000c9", "170000ca", "170000cb", "170000cc", "170000cd", "170000ce",
                     "170000cf", "170000d0", "170000d1", "170000d2", "170000d3", "170000d4", "170000d5"),
    "binding.repository": ("06000263", "06000264", "06000265", "06000267", "170000e2", "170000e3", "170000e4",
                           "14000007", "14000008", "14000009", "06000533", "06000534", "06000535", "0600055d",
                           "060005bb", "060005bc", "060005bf", "060005c0", "060005c1", "170001f0", "060005c4", "1400000d"),
    "binding.message": ("1400000a", "060005e7"),
    "binding.callback": ("06000028", "06000029", "1700000d", "1700000e", "1700000f", "060005ba", "0600055e"),
    "devtools.detach": ("0600076f",),
    "devtools.events": ("0600076b", "0600076d", "0600076e"),
    "registration.unregister": ("0600076c",),
    "renderer.handler": ("06000517", "06000518", "06000519"),
    "renderer.execute": ("0600051a",),
    "renderer.context": ("06000139", "0600013a", "0600013b", "0600013c"),
    "process.tasks": ("060005e0",),
    "process.schemes": ("06000158", "0600030e"),
    "time.roundtrip": ("060005a9", "060005aa"),
    "counter.lifecycle": ("060005b3", "060005b4", "170001ef", "060005b6", "060005b7", "060005b8"),
    "counter.cancel": ("060005b9",),
    "value.Bool": ("0600031a",), "value.Double": ("0600031b",), "value.Int": ("0600031c",),
    "value.String": ("0600031d",), "value.Dictionary": ("0600031e",), "value.List": ("0600031f",),
    "value.disposed": ("17000113", "06000320"),
    "browser.state": ("0600015a", "06000164", "17000079", "1700007d", "1700007e", "1700007f", "17000082"),
    "frame.identity": ("06000169", "0600016a", "17000080", "170000d6", "170000d7", "170000d9",
                       "170000da", "170000db", "170000dc", "170000dd"),
    "frame.enumeration": ("0600016b", "0600016c", "0600016d", "0600016f"),
    "frame.content": ("06000244", "06000245", "06000246", "06000247", "06000441"),
    "control.handlers": ("17000118", "06000132", "06000133", "06000134", "06000135"),
    "renderer.node": ("17000121", "0600021a", "170000c2", "170000c3", "170000c4"),
    "control.handlerReplacement": ("17000115", "17000116", "17000119", "1700011a", "1700011b", "1700011c", "1700011d",
                         "1700011f", "17000122", "17000123", "17000124", "17000125", "06000120",
                         "06000121", "06000122", "06000123", "0600012c", "0600012d"),
    "dialog.navigation": ("0600002c", "0600002d", "17000010", "06000128", "06000129", "0600012a", "0600012b"),
    "permission.requests": ("06000136", "0600002f", "06000030"),
    "permission.prompt": ("06000137", "06000138", "06000031"),
    "print.pdf": ("0600018d", "06000032", "17000011"),
    "dialog.selection": ("0600018f", "06000110", "06000024", "06000025", "1700000c", "06000775"),
    "download.transfer": ("0600019e", "0600011b", "0600011c", "0600011d", "06000017", "17000007",
                          "06000020", "06000021", "06000022", "1700000b"),
    "input.composition": ("06000186", "06000187", "06000188", "06000189"),
    "input.capture": ("06000192", "060001a0"),
    "input.touchSequence": ("06000198",),
    "input.wheel": ("06000197",),
    "control.focus": ("060001fb", "06000193", "0600019b"),
    "input.keyEvent": ("06000194",),
    "control.display": ("06000111", "06000112", "06000113", "06000114", "06000115", "06000116", "06000117",
                        "06000119", "0600011a", "0600019a", "17000117", "17000126", "170000a8",
                        "060005e2", "060005e3", "060005e4", "060005e5", "060005e6", "060005e8", "060005e9",
                        "060005ea", "060005eb", "060005ec"),
    "control.event.ConsoleMessage.received": ("14000001",),
    "control.event.StatusMessage.received": ("14000002",),
    "control.event.FrameLoadStart.received": ("14000003",),
    "control.created": ("060005ab", "060005af", "060005e1"),
    "control.services": ("170001eb", "170001ed"),
    "control.context": ("17000128", "170001f3", "170001f4"),
    "control.initialLoad": ("06000323", "06000324"),
    "control.resize": ("060005b2",),
    "control.size": ("0600034d",),
    "control.navigation": ("060001f2", "060001f3", "060001f4", "170000a9", "170000aa", "17000127",
                           "14000004", "14000005", "14000006"),
    "frame.transition": ("06000124", "06000125", "06000126", "06000127"),
    "frame.post": ("06000248",),
    "frame.focus": ("170000d8",),
    "frame.history": ("0600023c", "0600023d", "06000241", "06000242"),
    "frame.clipboard": ("0600023e", "0600023f", "06000240"),
    "frame.source": ("06000243",),
    "frame.load": ("06000249",),
    "host.protocol": ("06000175", "06000176", "06000177", "06000178", "06000179"),
    "menu.link": ("1700011e", "06000196", "06000039", "0600003a", "17000014",
                  "0600010a", "0600010b", "0600010c", "0600010d",
                  *(f"1700{token:04x}" for token in range(0xad, 0xc1)),  # IContextMenuParams
                  "170000e5", *(f"0600{token:04x}" for token in range(0x26f, 0x29f))),  # IMenuModel
    "network.scheme": ("060002e8", "060002e9", "0600013d", "0600013e", "060003ff"),
    "network.request": ("06000142", "0600014f", "06000150", "06000152", "06000153", "06000155", "0600010e", "0600010f"),
    "network.resolve": ("06000037", "17000013"),
    "network.tab": ("06000141",),
    "network.resource": ("06000149", "0600014b", "0600014d", "06000019", "0600001a", "17000008",
                         "06000771", "17000238", "06000773", "17000239"),
    "network.close": ("0600014e",),
    "network.filter": ("06000154", "0600030c", "0600030d"),
    "request.renderer": ("0600013f", "06000140", "06000146", "06000147"),
    "request.auth": ("06000143", "06000314", "06000014", "06000015", "17000006"),
    "request.certificate": ("06000144", "06000145", "06000034", "06000035", "17000012", "0600003c",
                            "17000015", "1700010e", "1700010f"),
    "network.protocol": ("06000156",),
    "resource.response": ("17000120", "060002fc", "17000106", "06000151", "06000148", "0600014a", "0600014c",
                          "0600030b", "17000107", "17000108", "17000109", "1700010b", "1700010c", "1700010d"),
    "window.configuration": ("0600036c", "0600036d", *(f"1700{token:04x}" for token in range(0x129, 0x136))),
    "host.mode": ("17000086",),
    "host.history": ("060001a3", "060001a4", "06000440"),
    "host.zoom": ("06000183", "06000184", "0600019c"),
    "host.mute": ("060001a8", "17000087"),
    "context.identity": ("17000084", "060002e4", "060002fa", "17000104", "17000105"),
    "context.dispose": ("17000103",),
    "cookies.manager": ("060002e7", "06000211", "06000212", "06000213", "06000214", "06000215",
                        "0600001e", "0600003e", "0600043f"),
    "cookies.dispose": ("170000c1",),
    "context.preferences": ("060002eb", "060002ec", "060002ed", "060002ee", "060002ef", "060002f0", "06000770"),
    "context.settings": ("060002e5", "060002f6", "060002f7", "060002f8", "060002f9"),
    "context.resolve": ("060002f5",),
    "context.cleanup": ("060002f1", "060002f2", "060002f3", "060002f4", "0600001c"),
    "frame.request": ("06000254",),
    "frame.script": ("0600024a", "0600024b"),
    "frame.disposal": ("170000de",),
    "settings.lifetime": ("060001e5", "170000a4", "170000a5"),
}
TOKENS = {"0x" + token: assertion for assertion, values in ASSERTIONS.items() for token in values}
CLIENT = {"0x06000171", "0x06000172", "0x06000173", "0x14000004", "0x14000005"}
CLIENT_ACCESSORS = {
    "0x14000004": ["0x0600016d", "0x0600016e"], "0x14000005": ["0x0600016f", "0x06000170"],
}
ACCESSORS = {
    **{f"0x1700{0x115 + i:04x}": [f"0x0600{0x326 + 2*i:04x}", f"0x0600{0x327 + 2*i:04x}"]
       for i in range(17) if i not in (3, 9, 11, 12)},
    "0x14000001": ["0x060001e6", "0x060001e7"],
    "0x14000002": ["0x060001e8", "0x060001e9"],
    "0x14000003": ["0x060001ea", "0x060001eb"],
    "0x170001f3": ["0x060005ee", "0x060005ef"],
    "0x170001f4": ["0x060005f0", "0x060005f1"],
    "0x1700011e": ["0x06000338", "0x06000339"],
    "0x17000120": ["0x0600033c", "0x0600033d"],
    "0x17000107": ["0x060002fd", "0x060002fe"], "0x17000108": ["0x060002ff", "0x06000300"],
    "0x17000109": ["0x06000301", "0x06000302"], "0x1700010b": ["0x06000304", "0x06000305"],
    "0x1700010c": ["0x06000306", "0x06000307"], "0x1700010d": ["0x06000308", "0x06000309"],
    "0x17000118": ["0x0600032c", "0x0600032d"],
    "0x17000121": ["0x0600033e", "0x0600033f"],
    **{f"0x1700{0x129 + i:04x}": [f"0x0600{0x34e + 2*i:04x}", f"0x0600{0x34f + 2*i:04x}"] for i in range(13)},
    "0x170000ff": ["0x060002da", "0x060002db"],
    "0x170000f3": ["0x060002c5", "0x060002c6"],
    "0x170000f6": ["0x060002ca", "0x060002cb"],
    "0x170000f7": ["0x060002cd", "0x060002ce"],
    "0x170000f8": ["0x060002cf", "0x060002d0"],
    "0x170000fa": ["0x060002d2", "0x060002d3"],
    "0x170000fe": ["0x060002d8", "0x060002d9"],
    "0x170000c6": ["0x0600021d", "0x0600021e"],
    "0x170000c9": ["0x06000221", "0x06000222"],
    "0x170000ca": ["0x06000223", "0x06000224"],
    "0x170000cb": ["0x06000225", "0x06000226"],
    "0x170000cf": ["0x0600022b", "0x0600022a"],
    "0x170000d0": ["0x0600022d", "0x0600022c"],
    "0x170000d1": ["0x0600022f", "0x0600022e"],
    "0x170000d2": ["0x06000230", "0x06000231"],
    "0x170000d3": ["0x06000232", "0x06000233"],
    "0x170000d4": ["0x06000234", "0x06000235"],
    "0x14000004": ["0x060001ec", "0x060001ed"], "0x14000005": ["0x060001ee", "0x060001ef"],
    "0x14000006": ["0x060001f0", "0x060001f1"],
    "0x170000e3": ["0x06000261", "0x06000262"], "0x170001f0": ["0x060005bd", "0x060005be"],
    "0x1400000a": ["0x06000321", "0x06000322"],
    "0x14000007": ["0x06000268", "0x06000269"], "0x14000008": ["0x0600026a", "0x0600026b"],
    "0x14000009": ["0x0600026c", "0x0600026d"], "0x1400000d": ["0x060005c2", "0x060005c3"],
}
CONTROL_IDENTITY = {
    "CefSharp.IChromiumWebBrowserBase::" + member for member in
    ("IsBrowserInitialized", "IsDisposed", "Address", "BrowserCore")
} | {"CefSharp.IWebBrowser::" + member for member in
     ("GetBrowser", "TryGetBrowserCoreById", "JavascriptObjectRepository")} | {
    "CefSharp.Internals.IWebBrowserInternal::BrowserAdapter",
    "CefSharp.Internals.IBrowserAdapter::JavascriptObjectRepository",
    "CefSharp.Internals.IBrowserAdapter::GetBrowser", "CefSharp.Internals.IBrowserAdapter::IsDisposed",
}
UPLOAD = ({"CefSharp.IFrame::CreateUrlRequest", "CefSharp.IResponse::GetHeaderByName", "CefSharp.IResponse::IsReadOnly"} |
          {"CefSharp.IUrlRequest::" + method for method in
           ("Response", "RequestStatus", "ResponseWasCached")} |
          {"CefSharp.IUrlRequestClient::" + method for method in
           ("OnUploadProgress", "OnDownloadProgress", "OnDownloadData", "OnRequestComplete")} |
          {"CefSharp.IPostData::" + method for method in
           ("AddElement", "RemoveElement", "RemoveElements", "CreatePostDataElement",
            "HasExcludedElements", "Elements", "IsReadOnly")} |
          {"CefSharp.IPostDataElement::" + method for method in
           ("Bytes", "File", "SetToEmpty", "Type", "IsReadOnly")} |
          {"CefSharp.IRequest::" + method for method in
           ("InitializePostData", "GetHeaderByName", "SetHeaderByName", "Headers")})
WINDOWLESS_DRAG = {
    "drag.source": {"CefSharp.IBrowserHost::DragSourceEndedAt", "CefSharp.IBrowserHost::DragSourceSystemDragEnded",
                    "CefSharp.Internals.IRenderWebBrowser::StartDragging", "CefSharp.OffScreen.IRenderHandler::StartDragging"} |
                   {"CefSharp.IImage::" + method for method in
                    ("GetAsBitmap", "GetAsJPEG", "GetAsPNG", "GetRepresentationInfo", "HasRepresentation",
                     "IsSame", "Height", "Width", "IsEmpty", "RemoveRepresentation")},
    "drag.target": {"CefSharp.IBrowserHost::DragTarget" + method for method in
                    ("DragEnter", "DragOver", "DragLeave", "DragDrop")},
}
OFFSCREEN = {
    "render.external": {f"CefSharp.{interface}::{member}" for interface in
                        ("OffScreen.IRenderHandler", "Internals.IRenderWebBrowser")
                        for member in ("GetScreenInfo", "GetViewRect", "OnPaint")},
    "control.lifetime": {"CefSharp.IChromiumWebBrowserBase::FrameLoadStart", "CefSharp.IWebBrowser::DisplayHandler",
                         "CefSharp.IWebBrowser::Load", "CefSharp.IWebBrowser::WaitForInitialLoadAsync"},
    "frame.lifecycle": {"CefSharp.IFrameHandler::" + method for method in
                        ("OnFrameCreated", "OnFrameAttached", "OnFrameDetached")},
    "frame.navigation": {"CefSharp.IFrame::LoadRequest", "CefSharp.IFrame::CreateUrlRequest"},
    "frame.edit": {"CefSharp.IFrame::" + method for method in ("SelectAll", "Delete", "Undo", "Redo")},
    "page.display": {"CefSharp.IDisplayHandler::" + method for method in
                     ("OnAddressChanged", "OnTitleChanged", "OnConsoleMessage", "OnLoadingProgressChange")},
}
LIFETIME = {
    "popup.lifecycle": {"CefSharp.ILifeSpanHandler::" + method for method in
                        ("OnBeforePopup", "OnAfterCreated", "OnBeforeClose", "DoClose")} |
                       {"CefSharp.IPopupFeatures::" + name for name in ("X", "Y", "Width", "Height", "IsPopup")},
    "browser.close": {"CefSharp.IBrowserHost::" + method for method in
                      ("CloseBrowser", "TryCloseBrowser", "GetWindowHandle", "GetOpenerWindowHandle", "IsDisposed")},
}
WINDOWS = {
    "forms.control": {"CefSharp.WinForms.IWinFormsChromiumWebBrowser::" + member for member in
                      ("TitleChanged", "AddressChanged", "IsBrowserInitializedChanged", "CanSelect", "Select")},
    "wpf.external": {"CefSharp.Wpf.IRenderHandler::OnPaint", "CefSharp.Internals.IRenderWebBrowser::OnPaint",
                     "CefSharp.Internals.IRenderWebBrowser::GetScreenInfo", "CefSharp.Internals.IRenderWebBrowser::GetViewRect"},
    "wpf.hooks": {"CefSharp.Wpf.IWpfKeyboardHandler::" + method for method in
                  ("Setup", "HandleKeyPress", "HandleTextInput")} |
                 {"CefSharp.Wpf.Internals.IMousePositionTransform::" + method for method in
                  ("UpdatePopupSizeAndPosition", "OnPopupShow", "TransformMousePoint")} |
                 {"CefSharp.Wpf.IWpfWebBrowser::Paint", "CefSharp.Wpf.IWpfWebBrowser::VirtualKeyboardRequested"},
    "wpf.commands": {"CefSharp.Wpf.IWpfChromiumWebBrowser::" + member for member in
                     ("BackCommand", "ForwardCommand", "ReloadCommand", "StopCommand", "CleanupCommand",
                      "SelectAllCommand", "UndoCommand", "RedoCommand", "ToggleAudioMuteCommand", "ZoomLevel", "ZoomOutCommand")},
    "wpf.externalCommands": {"CefSharp.Wpf.IWpfChromiumWebBrowser::" + member for member in
                             ("CutCommand", "CopyCommand", "PasteCommand", "ViewSourceCommand")},
    "wpf.print": {"CefSharp.Wpf.IWpfChromiumWebBrowser::PrintCommand"},
    "wpf.control": {"CefSharp.Wpf.IWpfChromiumWebBrowser::" + member for member in
                    ("Dispatcher", "ZoomInCommand", "ZoomResetCommand", "ZoomLevelIncrement", "Title")},
    "host.search": {"CefSharp.IFindHandler::OnFindResult",
                    "CefSharp.IBrowserHost::PrintToPdf", "CefSharp.IPrintToPdfCallback::OnPdfPrintFinished"},
    "input.keyboard": {"CefSharp.IKeyboardHandler::OnPreKeyEvent"},
    "wpf.pointer": {"CefSharp.Internals.IRenderWebBrowser::OnCursorChange",
                    "CefSharp.Internals.IRenderWebBrowser::OnImeCompositionRangeChanged"},
    "input.touch": {"CefSharp.IBrowserHost::SendTouchEvent"},
    "audio.capture": {"CefSharp.IAudioHandler::" + method for method in
                      ("GetAudioParameters", "OnAudioStreamStarted", "OnAudioStreamPacket", "OnAudioStreamStopped")},
    "dialog.file": {"CefSharp.IBrowserHost::RunFileDialog", "CefSharp.IDialogHandler::OnFileDialog",
                    "CefSharp.IFileDialogCallback::Continue", "CefSharp.IFileDialogCallback::Cancel",
                    "CefSharp.Callback.IRunFileDialogCallback::OnFileDialogDismissed"},
    "dialog.script": {"CefSharp.IJsDialogHandler::OnJSDialog", "CefSharp.IJsDialogCallback::IsDisposed"},
    "menu.custom": ({"CefSharp.IContextMenuHandler::OnBeforeContextMenu", "CefSharp.IContextMenuHandler::RunContextMenu",
                     "CefSharp.IContextMenuHandler::OnContextMenuCommand", "CefSharp.IContextMenuHandler::OnContextMenuDismissed",
                     "CefSharp.IContextMenuParams::IsDisposed", "CefSharp.IRunContextMenuCallback::Continue",
                     "CefSharp.IRunContextMenuCallback::Cancel"} |
                    {"CefSharp.IMenuModel::" + method for method in ("AddCheckItem", "GetCommandIdAt", "Count", "GetLabel",
                                                                   "SetChecked", "IsCheckedAt", "SetAccelerator", "GetAcceleratorAt",
                                                                   "AddSubMenu", "GetSubMenuAt", "AddRadioItem", "InsertSeparatorAt",
                                                                   "SetLabelAt", "GetLabelAt", "GetGroupIdAt", "SetCheckedAt",
                                                                   "SetEnabledAt", "IsEnabledAt", "SetVisibleAt", "IsVisibleAt")}),
    "permission.media": {"CefSharp.IPermissionHandler::OnRequestMediaAccessPermission", "CefSharp.IMediaAccessCallback::Cancel"},
}
STATES = ("verified", "partial", "missing", "pending", "inapplicable")


def host_operation(row, host, claims, probes, rid):
    if not row["asset"].endswith("/CefSharp.dll"):
        return None
    name = row.get("name", "")
    if name.startswith("CefSharp.IWindowInfo::SetAs") and row["token"] in {
            "0x06000368", "0x06000369", "0x0600036a", "0x0600036b"}:
        require("host.windows" in claims, "Missing window configuration assertions")
        if not rid.startswith("win-"):
            if row["token"] == "0x06000368":
                return "inapplicable", "The locked SetAsChild(IntPtr) contract requires GetClientRect(HWND)"
            require("host.explicitBounds" in claims, "Missing portable window configuration and creation guard")
            return "verified", "host.explicitBounds: CefSharp metadata matches Windows, native creation rejected"
        return "verified", "host.windows"
    if row["interface"] != "CefSharp.IBrowserHost":
        return None
    method = name.split("::")[-1]
    effect = {"Invalidate": "invalidate", "WasHidden": "visibility", "WasResized": "resize",
              "SendExternalBeginFrame": "external", "WindowlessFrameRate": "rate"}.get(method)
    if effect:
        if host == "WinForms":
            return "inapplicable", "WinForms creates a native child HWND without a windowless frame handler or external frame clock"
        assertion = ("wpf." if host == "WPF" else "render.") + effect
        require(assertion in claims, f"Missing {host} assertion {assertion}")
        return "verified", assertion
    if method == "Print" and row["token"] == "0x0600018c":
        if rid == "osx-arm64" and probes.get("printPanel") == "cancelled":
            return "verified", "AppKit cancellation and paired beforeprint/afterprint"
        if not rid.startswith("win-"):
            return "pending", "No controlled native print dialog cancellation on this host"
        require("print.windows" in claims, f"Missing {host} print cancellation")
        return "verified", "print.windows"
    if method == "SendKeyEvent" and row["token"] == "0x06000195":
        require("input.messages" in claims, "Missing keyboard message sequence")
        if host != "WinForms":
            require("host.winmessage" in claims, "Missing window message test")
        return "verified", "input.messages"
    if method == "AddWordToDictionary":
        word = {"WinForms": "cefformsword", "WPF": "cefwpfword"}.get(host, "cefoffscreenword")
        require("host.dictionary.noSelection" in claims, "Missing dictionary call")
        if word in probes.get("dictionary", []) and word in probes.get("officialDictionary", []):
            return "verified", "Custom Dictionary.txt: " + word
        return "partial", "Dictionary call observed without a persisted host word"
    if method == "ReplaceMisspelling":
        require("host.dictionary.noSelection" in claims, "Missing spelling check")
        control = host if host in ("WPF", "WinForms") else "OffScreen"
        actual = probes.get("spelling", {}).get(control)
        baseline = probes.get("officialSpelling", {}).get(control)
        require("host.dictionary.checked" in claims and actual in ("corrected", "unmarked") and
                baseline in ("corrected", "unmarked"), "Missing spelling outcome")
        if actual == baseline == "corrected":
            return "verified", "host.dictionary.noSelection + marked word and exact replacement"
        return "partial", f"No-selection check passed. Spelling result {actual}, Windows reference {baseline}"
    if method in ("CanExecuteChromeCommand", "ExecuteChromeCommand"):
        require("host.commands" in claims, "Missing Chrome command check")
        if method == "ExecuteChromeCommand":
            if host == "WinForms":
                require("host.chromeZoom" in claims, "Missing enabled Chrome command on WinForms")
                return "verified", "host.chromeZoom + host.commands"
            require("host.zoomCommand" not in claims, "Unexpected Chrome command on windowless Alloy")
            return "verified", "CEF 158 cef_types_runtime.h requires Alloy for windowless hosts. Disabled zoom preserved scale."
        return "verified", "host.commands"
    if method in ("NotifyMoveOrResizeStarted", "NotifyScreenInfoChanged"):
        require("host.notifications" in claims, "Missing window notifications")
        if method == "NotifyScreenInfoChanged":
            if host == "WinForms":
                return "inapplicable", "Screen info notifications require windowless rendering"
            assertion = "wpf.external" if host == "WPF" else "render.external"
            require(assertion in claims, "Missing screen info callback")
            return "verified", "host.notifications + " + assertion
        if rid == "osx-arm64":
            return "inapplicable", "CEF 158 cef_browser_capi.h restricts notify_move_or_resize_started to Windows and Linux"
        if host == "WinForms":
            require("forms.popup" in claims, "Missing native dropdown dismissal")
            return "verified", "host.notifications + forms.popup"
        require("render.popup" in claims, f"Missing {host} popup dismissal")
        return "verified", "render.popup"
    if method in ("Find", "StopFinding", "ShowDevTools", "CloseDevTools", "HasDevTools"):
        assertion = "host.find" if method in ("Find", "StopFinding") else "host.tools"
        require(assertion in claims, f"Missing {host} assertion {assertion}")
        return "verified", assertion
    return None


def classify(row, host, claims, direct, probes, rid="win-x64"):
    name = row["interface"]
    desktop = host in ("WPF", "WinForms")
    if row.get("name") in UPLOAD:
        require("request.upload" in claims, f"Missing {host} upload")
        return "verified", "request.upload"
    if name == "CefSharp.IBrowserHost" and row["token"] == "0x17000085" and host != "WinForms":
        require(row.get("accessors") == ["0x060001a5", "0x060001a6"] and "host.rate" in claims,
                f"Missing {host} windowless frame rate read/write")
        return "verified", "host.rate"
    if name == "CefSharp.IValue" and host == "WinForms":
        return "inapplicable", "Native HWND has no IRenderWebBrowser.AccessibilityHandler"
    if (name.startswith("CefSharp.Wpf.") and host != "WPF" or
            name.startswith("CefSharp.WinForms.") and host != "WinForms" or
            name.startswith("CefSharp.OffScreen.") and desktop):
        return "inapplicable", "Control-specific declaration in " + row["asset"]
    if row["token"] in direct and row["asset"].endswith("/CefSharp.dll"):
        return "missing", "Unconditional NotSupportedException in primary implementation"
    if name == "CefSharp.Internals.IRenderWebBrowser" and host == "WinForms":
        return "inapplicable", "The locked WinForms ChromiumWebBrowser does not implement IRenderWebBrowser"
    if host == "WPF" and row.get("name") == "CefSharp.Internals.IRenderWebBrowser::OnVirtualKeyboardRequested":
        require("wpf.hooks" in claims and row["asset"].endswith("/CefSharp.dll"), "Missing WPF keyboard callback")
        return "verified", "wpf.hooks"
    client = name == "CefSharp.DevTools.IDevToolsClient" and row["asset"].endswith("/CefSharp.Core.dll")
    if (client and row["token"] in CLIENT) or (row["asset"].endswith("/CefSharp.dll") and row["token"] in TOKENS):
        event = "devtools.events" if client else TOKENS[row["token"]]
        require(event in claims, f"Missing {host} assertion {event}")
        if event.startswith("control.event."):
            require(event.removesuffix("received") + "detached" in claims, f"Missing detachment for {event}")
        expected = (CLIENT_ACCESSORS if client else ACCESSORS).get(row["token"])
        require(row.get("accessors") == expected if expected else len(row.get("accessors", [])) <= 1,
                "Incomplete accessor coverage")
        return "verified", event
    if row["asset"].endswith("/CefSharp.dll") and row["token"] == "0x06000118":
        if host == "WinForms":
            require("control.WinForms.nativeTooltip" in claims and "control.display" in claims and
                    "control.tooltip" not in claims, "Missing native HWND hover comparison")
            return "verified", "Two titled HWND hovers: cursor and status received, no tooltip callback on either runtime"
        require("control.tooltip" in claims, "Missing OSR tooltip")
        return "verified", "control.tooltip"
    callback = {"0x17000078": "process.context", "0x06000107": "process.context",
                "0x06000108": "process.schedule", "0x06000109": "process.relaunch"}.get(row["token"])
    if callback and row["asset"].endswith("/CefSharp.dll"):
        require(callback in claims, f"Missing {host} assertion {callback}")
        return "verified", callback
    if name == "CefSharp.IBrowserSettings" and len(row.get("accessors", [])) == 2:
        prop = row["name"].split("::")[-1]
        require(prop in SETTINGS and row["asset"].endswith("/CefSharp.dll"), f"Unexpected setting {prop}")
        index = SETTINGS.index(prop)
        require(row["token"] == f"0x{0x17000089 + index:08x}" and
                row["accessors"] == [f"0x{0x060001ad + 2 * index + i:08x}" for i in (0, 1)] and
                "settings.roundtrip" in claims, f"Invalid {host} settings accessors for {prop}")
        effect = probes.get("settings", {}).get(prop)
        if not effect:
            return "partial", f"Missing {host} {prop} effect"
        return "verified", f"settings.roundtrip + {host} settingsEffects.{prop}: {effect}"
    operation = host_operation(row, host, claims, probes, rid)
    if operation:
        return operation
    for assertion, methods in LIFETIME.items():
        if row["asset"].endswith("/CefSharp.dll") and row["name"] in methods:
            require(assertion in claims, f"Missing {host} assertion {assertion}")
            return "verified", assertion
    if row["name"] in CONTROL_IDENTITY:
        require("control.identity" in claims, f"Missing {host} control identity")
        return "verified", "control.identity"
    if row.get("name") in {"CefSharp.IAccessibilityHandler::OnAccessibilityTreeChange",
                           "CefSharp.IAccessibilityHandler::OnAccessibilityLocationChange",
                           "CefSharp.Internals.IRenderWebBrowser::AccessibilityHandler",
                           "CefSharp.IBrowserHost::SetAccessibilityState"}:
        if host == "WinForms":
            if name == "CefSharp.IAccessibilityHandler":
                return "inapplicable", "Native accessibility uses the HWND instead of the windowless accessibility handler"
            require("forms.accessibility" in claims, "Missing native accessibility tree")
            return "verified", "forms.accessibility"
        require({"accessibility.changes", "value.disposed"} <= set(claims), f"Missing {host} accessibility changes")
        return "verified", "accessibility.changes"
    if name in ("CefSharp.Internals.IRenderWebBrowser", "CefSharp.OffScreen.IRenderHandler"):
        method = row["name"].split("::")[-1]
        if method in ("GetScreenPoint", "OnPopupSize", "OnPopupShow", "UpdateDragCursor"):
            require("render.popup" in claims, f"Missing {host} popup and drag cursor")
            return "verified", "render.popup"
        if not desktop and method in ("OnCursorChange", "OnImeCompositionRangeChanged", "OnVirtualKeyboardRequested"):
            require("render.input" in claims, f"Missing {host} render input")
            return "verified", "render.input"
    if row["name"] == "CefSharp.IDragHandler::OnDragEnter":
        assertion = "drag.ole" if host == "WinForms" else "drag.enter"
        require(assertion in claims, f"Missing {host} {assertion}")
        return "verified", assertion
    if row["name"] == "CefSharp.IDragHandler::OnDraggableRegionsChanged":
        require("drag.regions" in claims, f"Missing {host} draggable region")
        return "verified", "drag.regions"
    if row["name"] == "CefSharp.IAudioHandler::OnAudioStreamError":
        control = host if desktop else "OffScreen"
        require("audio.stream" in claims, "Missing audio samples and recovery")
        if control in probes.get("audioDisconnects", []) and control in probes.get("officialDisconnects", []):
            return "verified", "Audio utility disconnected during capture, error received and second stream sampled"
        return "pending", "No paired audio utility disconnect"
    if row["name"] in WINDOWS["audio.capture"]:
        require("audio.stream" in claims, f"Missing {host} audio stream")
        if host == "WPF":
            require("audio.capture" in claims, "Missing WPF audio fixture")
        return "verified", "audio.stream"
    for assertion, methods in WINDOWLESS_DRAG.items():
        if row["name"] in methods:
            if host == "WinForms":
                if name == "CefSharp.IImage" and "forms.imageTransfer" in claims:
                    require("drag.ole" in claims, "Missing native image consumer")
                    return "verified", "forms.imageTransfer: WinForms OLE callback consumed in-process CEF source and decoded PNG"
                if name == "CefSharp.IBrowserHost" and "forms.control" in claims:
                    return "inapplicable", "CEF 158 cef_browser_capi.h restricts drag source and target methods to windowless views"
                break
            require(assertion in claims, f"Missing {host} assertion {assertion}")
            return "verified", assertion
    if row["name"] in {"CefSharp.OffScreen.IRenderHandler::OnAcceleratedPaint",
                       "CefSharp.Internals.IRenderWebBrowser::OnAcceleratedPaint",
                       "CefSharp.Wpf.IRenderHandler::OnAcceleratedPaint"}:
        key = "wpfTexture" if host == "WPF" else "texture"
        mode = probes.get(key)
        if not rid.startswith("win-"):
            require(mode == "unsupported" and "render.textureContract" in claims, "Missing D3D11 creation guard")
            return "inapplicable", "Locked IWindowInfo.SharedTextureEnabled requires Windows D3D11, adapter rejected creation"
        if mode in ("texture:Bgra8888", "texture:Rgba8888") and mode == probes.get("officialTextures", {}).get(key):
            return "verified", "Matched DXGI format and dirty bounds on CEF UI while the shared handle was borrowed"
        return "pending", "No paired accelerated callback: " + str(mode)
    if desktop:
        for assertion, methods in WINDOWS.items():
            if host == "WinForms" and assertion not in ("forms.control", "input.keyboard"):
                continue
            if row["name"] in methods:
                if assertion == "wpf.hooks":
                    require(row["asset"].endswith("/CefSharp.Wpf.dll"), "Wrong WPF hook asset")
                    if row["interface"] == "CefSharp.Wpf.IWpfWebBrowser":
                        first = 0x060000eb if row["name"].endswith("::Paint") else 0x060000ed
                        require(row.get("accessors") == [f"0x{first:08x}", f"0x{first + 1:08x}"], "WPF event accessors")
                if assertion in ("wpf.commands", "wpf.externalCommands", "wpf.print"):
                    index = int(row["token"], 16) - 0x1700003e
                    expected = [f"0x{0x060000d1 + index:08x}"]
                    if row["name"].endswith("::ZoomLevel"):
                        expected.append("0x060000e4")
                    require(row["asset"].endswith("/CefSharp.Wpf.dll") and row.get("accessors") == expected,
                            "Incorrect WPF command accessors")
                require(assertion in claims, f"Missing {host} assertion {assertion}")
                return "verified", assertion
    else:
        for assertion, methods in OFFSCREEN.items():
            if row["name"] in methods:
                require(assertion in claims, f"Missing {host} assertion {assertion}")
                return "verified", assertion
    return "pending", "Scenario mapping only" if row["cases"] else "No assertion linked"


def interface_results(name, members, hosts):
    lifecycle = {
        "CefSharp.IRegistration": (None, "registration.unregister"),
        "CefSharp.WinForms.IWinFormsWebBrowser": ("WinForms", "forms.control"),
        "CefSharp.Wpf.HwndHost.IWpfWebBrowser": ("WPF", "wpf.control"),
    }
    results = {}
    for host, data in hosts.items():
        if members:
            counts = Counter(m["hosts"][host]["state"] for m in members)
            applicable = len(members) - counts["inapplicable"]
            passed = counts["verified"] == applicable
        else:
            target, assertion = lifecycle[name]
            applicable = int(target is None or host.endswith(" " + target))
            passed = assertion in data["assertions"]
        results[host] = "inapplicable" if not applicable else "verified" if passed else "incomplete"
    return results


def direct_tokens(sources, rid):
    gaps, _ = sources[rid]
    require(gaps["rid"] == rid, f"Unexpected findings for {rid}")
    return {s.split()[0] for s in gaps["direct"]}


def renderer_evidence(run):
    hosts = {".NET 8 OffScreen"} if run["backend"] == "console" else {"WPF", "WinForms", "Desktop OffScreen"}
    records = run["process"].get("renderer", {})
    require(set(records) == hosts, "Missing custom renderer hosts")
    require(len({r["browser"] for r in records.values()}) == len(hosts), "Reused renderer browser")
    for host, row in records.items():
        first, second = row["observations"]
        require(first["frame"] and first["frame"] != second["frame"] and second["previous"] == first["frame"] and
                first["count"] == 0 and second["count"] == 1 and
                second["expired"] is (None if run["backend"] == "official" else True) and all(
                    o["pid"] == row["renderer"] and o["browser"] == row["browser"] and o["initialized"] == 1 and
                    o["sameThread"] and o["failed"] and o["error"]["LineNumber"] == 7
                    for o in (first, second)), f"Invalid V8 observations on {host}")
        require(row["browser"] > 0 and row["renderer"] > 0 and row["parent"] > 0 and row["parent"] != row["renderer"] and
                row["events"] == ["webkit", "created", "execute", "exception", "released", "recreated"],
                f"Invalid custom renderer on {host}")
    return records


def summarize(inventory, sources, runs):
    references = {r["rid"]: r for r in runs if r["backend"] == "official"}
    official = references["win-x64"]
    reference = official["process"]["probes"]
    require(reference["titleChanged"] and reference["frameSource"] == "fixture", reference)
    rows = [r for r in inventory["members"] if "interface" in r]
    require(len(rows) == 682 and len(inventory["interfaces"]) == 102, "Invalid denominators")
    results = {}
    for run in runs:
        official = references.get(run["rid"], references["win-x64"])
        reference = official["process"]["probes"]
        renderer = renderer_evidence(run)
        for record in renderer.values():
            reference_error = official["process"]["renderer"]["Desktop OffScreen"]["observations"][0]["error"]
            require(all(o["error"] == reference_error for o in record["observations"]), "Renderer V8 exception mismatch")
        if run["backend"] == "official":
            continue
        direct = direct_tokens(sources, run["rid"])
        process = run["process"]
        require(len(reference["defaults"]) == 29 and process["probes"]["defaults"] == reference["defaults"],
                f"BrowserSettings defaults differ on {run['rid']} {run['backend']}")
        desktop = run["backend"] == "replacement"
        hosts = {"Desktop OffScreen" if desktop else ".NET 8 OffScreen": process["contracts"]}
        if desktop:
            hosts.update({k: process["desktop"][k] for k in ("WPF", "WinForms")})
        probes = dict(process["probes"], officialDisconnects=reference.get("audioDisconnects", []),
                      officialSpelling=reference.get("spelling", {}),
                      officialDictionary=reference.get("dictionary", []),
                      officialTextures={k: reference.get(k) for k in ("texture", "wpfTexture")})
        effects = settings_by_host(run)
        for host, claims in hosts.items():
            probes["settings"] = effects[host if host in ("WPF", "WinForms") else "OffScreen"]
            validate_contracts(claims, host != "WinForms", host if host in ("WPF", "WinForms") else "OffScreen")
            # All controls in the desktop fixture share one CEF process and task schedulers.
            require(process["callbacks"] == official["process"]["callbacks"], "Process callbacks differ")
            if not desktop:
                require("callbackProbe" in process, "Missing console callbacks")
                claims = sorted(set(claims) | set(process["callbacks"]))
            else:
                shared = [event for event in process["contracts"] if event.startswith("process.")]
                claims = sorted(set(claims) | set(shared) | set(process["callbacks"]))
            require(host in renderer, f"Missing renderer for {host}")
            claims = sorted(set(claims) | {"renderer.handler", "renderer.execute"})
            label = run["rid"] + " " + host
            counts = Counter()
            for row in rows:
                state, reason = classify(row, host, claims, direct, probes, run["rid"])
                row.setdefault("hosts", {})[label] = dict(state=state, reason=reason)
                counts[state] += 1
            applicable = len(rows) - counts["inapplicable"]
            results[label] = dict(counts={s: counts[s] for s in STATES}, applicable=applicable,
                                  coverage=counts["verified"] / applicable, assertions=claims,
                                  probes=process["probes"] if "OffScreen" in host else None)
    require(len(results) == len(sources) + 3 * len(references), "Incomplete host matrix")
    for row in rows:
        states = {v["state"] for v in row["hosts"].values()} - {"inapplicable"}
        row["verified"] = states == {"verified"}
    interfaces = {}
    for name, size in inventory["interfaces"].items():
        members = [r for r in rows if r["interface"] == name]
        require(len(members) == size, name)
        states = interface_results(name, members, results)
        interfaces[name] = dict(total=size, passed=set(states.values()) - {"inapplicable"} == {"verified"},
                                verified=sum(r["verified"] for r in members), hosts=states)
    return dict(commit=official["commit"], version=inventory["version"], hosts=results, officialProbes=reference,
                verifiedMembers=sum(r["verified"] for r in rows), verifiedInterfaces=sum(i["passed"] for i in interfaces.values()),
                interfaces=interfaces, members=rows, gaps={rid: {k: len(data[k]) for k in ("direct", "unmatched", "unresolved")}
                                                    for rid, (data, _) in sorted(sources.items())})


def markdown(report):
    lines = ["# API behavior coverage", "", report["commit"], "",
             f'{report["verifiedMembers"]}/682 members and {report["verifiedInterfaces"]}/102 interfaces verified.', "",
             "| Host | Verified | Partial | Missing | Pending | Inapplicable | Coverage | Verified interfaces |",
             "|---|---:|---:|---:|---:|---:|---:|---:|"]
    for host, data in sorted(report["hosts"].items()):
        values = " | ".join(str(data["counts"][s]) for s in STATES)
        states = Counter(i["hosts"][host] for i in report["interfaces"].values())
        applicable = len(report["interfaces"]) - states["inapplicable"]
        lines.append(f'| {host} | {values} | {data["coverage"]:.2%} | {states["verified"]}/{applicable} |')
    lines += ["", "## Public declarations", "",
              f'{sum(report["declarationCounts"].values())} declarations checked against six locked reference assets. Runtime reports cover {len(report["gaps"])} RIDs. '
              f'{report["linkedDeclarations"]} have a direct caller or implementation link. '
              'Links alone do not establish behavior.', ""]
    lines.extend(f"- {name} ({count})" for name, count in report["declarationCounts"].items())
    lines += ["", "### Windows call graph and samples", "",
              "Static paths and proxy calls do not prove native behavior. Accessors link to their owning member.", ""]
    for field in ("windowsStatic", "windowsSamples", "windowsSerialization"):
        lines.extend(f"- {name} ({count})" for name, count in sorted(report[field].items()))
    for field, title in (("evidenceCounts", "All declaration evidence"), ("methodEvidence", "Method evidence"),
                         ("pendingReasons", "Pending declaration reasons")):
        lines += ["", "### " + title, ""]
        lines.extend(f"- {name} ({count})" for name, count in sorted(report[field].items()))
    lines += ["", "## Runtime", ""]
    lines.extend(f"- {rid} {count} {name}" for rid, gaps in report["gaps"].items() for name, count in gaps.items())
    lines += ["", "## Interfaces", "", "| Declaration | Verified | Complete |", "|---|---:|---|"]
    for name, item in sorted(report["interfaces"].items()):
        lines.append(f'| {name} | {item["verified"]}/{item["total"]} | {item["passed"]} |')
    return "\n".join(lines) + "\n"


def outstanding(report):
    return {
        host: [dict(asset=row["asset"], token=row["token"], name=row["name"], signature=row["signature"],
                    **row["hosts"][host]) for row in report["members"]
               if row["hosts"][host]["state"] not in ("verified", "inapplicable")]
        for host in sorted(report["hosts"])
    }


def public_paths(data, commit, members):
    require(data["commit"] == commit and data["rid"] == "win-x64" and not data["unmatched"],
            "Stale or unresolved Windows call graph")
    paths = {}
    for entry in data["declarations"]:
        key = entry["asset"], entry["token"]
        require(key not in paths and key in members, key)
        for field in ("kind", "group", "signature", "name", "referenceSha256"):
            require(entry[field] == members[key][field], (key, field))
        if entry.get("path"):
            require(entry["path"][0].split(" ")[0] == entry["implementation"] and
                    entry["path"][-1].startswith("CefSharp.Core.Runtime/"), (key, "path"))
        paths[key] = {k: entry[k] for k in ("static", "implementation", "path", "sample", "records", "loadFailure", "serialization", "invocation") if k in entry}
    require(paths.keys() == members.keys(), "Incomplete public call graph")
    samples = {(asset, row["kind"], row["name"]): paths[asset, token]["records"]
               for (asset, token), row in members.items() if row["kind"] in ("event", "type") and "sample" in paths[asset, token]}
    for key, path in paths.items():
        if "invocation" in path:
            row = members[key]
            operation = path["invocation"]["operation"]
            owner, method = row["name"].split("::")
            require(row["kind"] == "method" and path.get("implementation"), (key, "implementation"))
            if operation == "construct":
                require(method == ".ctor" and row["signature"] == "20 Void () genericArity=0", (key, "constructor"))
                source = key[0], "type", owner
            else:
                require(operation in ("add", "remove") and method.startswith(operation + "_"), (key, "event accessor"))
                source = key[0], "event", owner + "::" + method[len(operation) + 1:]
                require(members[key[0], row["accessorOf"]]["name"] == source[2], (key, "event owner"))
            require(samples.get(source) == [path["invocation"]["record"]], (key, "invocation record"))
        data = path.get("serialization")
        if not data:
            continue
        row = members[key]
        require("roundtrip.json#/" in data["record"] and data["key"], (key, "record"))
        if row["kind"] == "property":
            require(data["complete"] and data["observed"] == row["accessors"], (key, "accessors"))
            for token in row["accessors"]:
                accessor = paths[key[0], token].get("serialization", {})
                require(all(accessor.get(k) == data[k] for k in ("record", "key")), (key, token))
        else:
            require(row["kind"] == "method" and "accessorOf" in row and
                    data["operation"] in ("getter", "setter") and
                    row["name"].split("::")[-1].startswith(data["operation"][:3] + "_"), (key, "operation"))
    return paths


def declarations(inventory, report, graph=None):
    observed = {(m["asset"], m["token"]): m for m in report["members"]}
    require(len(observed) == len(report["members"]), "Duplicate behavior member")
    groups = Counter()
    hashes = {}
    rows = []
    seen = set()
    for row in inventory["members"]:
        asset = row["asset"]
        key = asset, row["token"]
        require(key not in seen, key)
        seen.add(key)
        require(hashes.setdefault(asset, row["referenceSha256"]) == row["referenceSha256"], asset)
        groups[row["group"]] += 1
        item = {k: row[k] for k in ("asset", "token", "name", "kind", "signature", "group",
                                    "accessorOf", "accessors", "defaultValue", "callers", "implementations") if k in row}
        item["behavior"] = "pending"
        if key in observed:
            item["behavior"] = "verified" if observed[key]["verified"] else "see host results"
        rows.append(item)
    require(len(hashes) == 6 and len(seen) == 19160 and observed.keys() <= seen, "Incomplete declaration inventory")
    require(not inventory["unmatchedLinks"], "Unmatched public declaration links")
    paths = public_paths(graph, report["commit"], {(m["asset"], m["token"]): m for m in inventory["members"]})
    for item in rows:
        key = item["asset"], item["token"]
        item["windows"] = paths[key]
        if item["group"] == "interface":
            if item["kind"] == "type":
                interface = report["interfaces"][item["name"]]
                item["behavior"] = "verified" if interface["passed"] else "see host results"
                item["hosts"] = interface["hosts"]
            else:
                parent = observed[item["asset"], item.get("accessorOf", item["token"])]
                if "accessorOf" in item:
                    require(item["token"] in parent["accessors"], (key, "accessor"))
                    item["behavior"] = "see owning member"
                item["hosts"] = parent["hosts"]
        elif "invocation" in item["windows"]:
            action = item["windows"]["invocation"]["operation"]
            item["behavior"] = "default construction tested" if action == "construct" else "proxy " + action + " tested"
        elif "serialization" in item["windows"]:
            data = item["windows"]["serialization"]
            if "operation" in data:
                item["behavior"] = "serialization " + data["operation"] + " tested"
            else:
                item["behavior"] = "serialization property tested"
        elif "loadFailure" in item["windows"]:
            item["behavior"] = "blocked by Windows Forms designer dependency"
        elif "sample" in item["windows"]:
            item["behavior"] = {"enum numeric round trip": "enum value tested",
                                "JSON round trip": "serialization sample only",
                                "client dispatch": "proxy only", "client subscription": "proxy only"}[item["windows"]["sample"]]
    invocations = Counter(p["invocation"]["operation"] for p in paths.values() if "invocation" in p)
    require(invocations == {"construct": 838, "add": 224, "remove": 224}, "Missing constructor or event probe")
    samples = Counter(p["sample"] for p in paths.values() if "sample" in p)
    require(samples == {"enum numeric round trip": 3057, "JSON round trip": 838,
                        "client dispatch": 634, "client subscription": 224}, "Missing public samples")
    serialization = Counter(p["serialization"].get("operation", "property") for p in paths.values() if "serialization" in p)
    require(serialization == {"property": 2819, "getter": 2819, "setter": 1892}, "Incomplete serialization probes")
    return dict(commit=report["commit"], serialization=dict(serialization), references=hashes, groups=dict(sorted(groups.items())),
                windowsImplementations=graph["hashes"], samples=dict(samples),
                static=dict(Counter(p["static"] for p in paths.values())),
                linked=sum(bool(r["callers"] or r["implementations"]) for r in rows),
                unmatchedLinks=inventory["unmatchedLinks"], declarations=rows)


def verify_inventory(rid, inventory, expected):
    require(inventory["version"] == PROFILE.name, rid)
    seen = set()
    for row in inventory["members"]:
        key = row["asset"], row["token"]
        require(key in expected and key not in seen, (rid, key))
        seen.add(key)
        for field in (row.keys() | expected[key].keys()) - {"cases", "callers", "implementations"}:
            require(field in row and field in expected[key] and row[field] == expected[key][field], (rid, key, field))
    require(seen == expected.keys(), f"Incomplete declaration inventory on {rid}")


def verify_references(sources):
    expected, interfaces = reference_rows(PROFILE)
    hashes = {package["id"] + "/" + path: digest for package in VERSIONS["packages"]
              for path, digest in package.get("sharedAssets", {}).items() if path.startswith("ref/")}
    for (asset, _), row in expected.items():
        require(hashes.get(asset) == row["referenceSha256"], asset)
    for rid, (_, path) in sources.items():
        inventory = read(path)
        require(inventory["interfaces"] == {name: len(rows) for name, rows in interfaces.items()}, rid)
        verify_inventory(rid, inventory, expected)


def link_models(rows, official, replacement):
    require(official == replacement and official, "Different or empty model observations")
    by_name = {r["name"]: r for r in rows if r["asset"].endswith("/CefSharp.dll") and r["kind"] in ("property", "type")}
    by_method = {r["windows"]["implementation"]: r for r in rows if r["windows"].get("implementation")}
    seen = set()
    owners = set()
    for index, entry in enumerate(official):
        owner = entry["type"]
        name = owner + "::" + entry["property"]
        require(name not in seen and entry["before"] == entry["restored"] != entry["changed"], name)
        seen.add(name)
        owners.add(owner)
        prop = by_name[name]
        methods = []
        for role, method in (("constructor", ".ctor"), ("getter", "get_" + entry["property"]),
                             ("setter", "set_" + entry["property"])):
            row = by_method[entry[role]]
            require(row["asset"] == prop["asset"] and row["name"] == owner + "::" + method, (name, role))
            methods.append(row)
        require(set(prop["accessors"]) == {m["token"] for m in methods[1:]}, name)
        for row in (by_name[owner], prop, *methods):
            require(row["behavior"] in ("pending", "managed model tested"), row["name"])
            row["windows"].setdefault("model", []).append(f"models.json#/{index}")
            row["behavior"] = "managed model tested"
    return len(owners), len(seen)


def link_domains(rows, official, replacement):
    require(official == replacement and official, "Different or empty domain observations")
    core = [r for r in rows if r["asset"].endswith("/CefSharp.Core.dll")]
    by_name = {r["name"]: r for r in core if r["kind"] in ("property", "type")}
    methods = {r["windows"]["implementation"]: r for r in core if r["windows"].get("implementation")}
    client = "CefSharp.DevTools.DevToolsClient"
    owners = set()
    for index, entry in enumerate(official):
        owner = entry["type"]
        require(owner not in owners, owner)
        owners.add(owner)
        prop = by_name[client + "::" + entry["property"]]
        getter = methods[entry["getter"]]
        factory = methods[entry["factory"]]
        ctor = methods[entry["constructor"]]
        require(prop["accessors"] == [getter["token"]] and
                getter["signature"] == f"20 {owner} () genericArity=0" and
                factory["name"] == client + "::.ctor" and ctor["name"] == owner + "::.ctor" and
                ctor["signature"] == "20 Void (CefSharp.DevTools.IDevToolsClient) genericArity=0", owner)
        for row in (by_name[client], factory, by_name[owner], ctor, prop, getter):
            require(row["behavior"] in ("pending", "domain construction tested"), row["name"])
            row["windows"].setdefault("domain", []).append(f"domains.json#/{index}")
            row["behavior"] = "domain construction tested"
    return len(owners)


def link_constants(rows, records):
    expected = {(Path(r["asset"]).stem, r["name"]): r for r in rows
                if r["kind"] == "field" and r.get("defaultValue") and r["behavior"] == "pending"}
    for index, record in enumerate(records):
        key = record["file"], record["type"] + "::" + record["name"]
        require(key in expected, key)
        row = expected.pop(key)
        data = bytes.fromhex(row["defaultValue"]["hex"])
        kind = row["defaultValue"]["type"]
        require(kind == row["signature"] and kind in ("Boolean", "Int32", "String"), key)
        if kind == "String":
            value = data.decode("utf-16-le")
        elif kind == "Int32":
            value = int.from_bytes(data, "little", signed=True)
        else:
            require(data in (bytes([0]), bytes([1])), key)
            value = bool(data[0])
        require(type(value) is type(record["value"]) and value == record["value"], key)
        row["windows"]["constant"] = f"constants.json#/{index}"
        row["behavior"] = "constant value tested"
    require(not expected, "Missing constant values")


def link_designer(rows, result):
    owner = "CefSharp.WinForms.ChromiumWebBrowserDesigner"
    require(result["type"] == owner and result["server"].startswith("Microsoft.DotNet.DesignTools.Server, ") and
            result["ink"] >= 100 and set(result["hidden"]) ==
            {"BackgroundImage", "BackgroundImageLayout", "Text", "Font", "ForeColor"}, "Invalid designer observation")
    expected = {owner: None}
    require(set(result["methods"]) == {".ctor", "OnPaintAdornments", "PreFilterProperties"}, "Designer methods")
    expected.update({owner + "::" + name: "CefSharp.WinForms/" + token for name, token in result["methods"].items()})
    for row in rows:
        if row["name"] not in expected:
            continue
        require(row["asset"].endswith("/CefSharp.WinForms.dll") and
                row["windows"].get("implementation") == expected.pop(row["name"]) and
                "loadFailure" in row["windows"], "Designer method mismatch")
        row["windows"]["designer"] = "designer.json"
        row["behavior"] = "tested with Windows Forms design server"
    require(not expected, "Missing designer declarations")


def link_managed(rows, official, replacement):
    require(official == replacement and official, "Different or incomplete managed observations")
    keys = {(r["type"], r.get("method"), r.get("mask"), r["active"]) for r in official}
    require(len(keys) == len(official), "Duplicate managed input")
    methods = {r["windows"]["implementation"]: r for r in rows if r["windows"].get("implementation")}
    records = {}
    for index, sample in enumerate(official):
        owner = sample["type"]
        observed = {".ctor": sample["constructor"]}
        if "method" in sample:
            require("dispatch" in sample and "direct" in sample, owner)
            observed[sample["method"]] = sample["implementation"]
        else:
            for name, target in sample["accessors"].items():
                prop = name[4:]
                require(name.startswith(("get_", "set_")) and prop in sample["output"], name)
                if name.startswith("set_"):
                    require(sample["output"][prop] != sample["output"][prop + "Changed"], name)
                observed[name] = target
        for name, target in observed.items():
            require(target in methods and methods[target]["name"] == owner + "::" + name, (owner, target))
            records.setdefault(target, []).append(index)
    for target, indices in records.items():
        row = methods[target]
        require(row["behavior"] == "pending" and {official[i]["active"] for i in indices} == {False, True}, target)
        row["windows"]["managed"] = [f"managed.json#/{i}" for i in indices]
        row["behavior"] = "managed comparison tested"
    methods_by_token = {(r["asset"], r["token"]): r for r in methods.values() if "managed" in r["windows"]}
    for row in rows:
        if row["kind"] != "property" or not row.get("accessors"):
            continue
        accessors = [methods_by_token.get((row["asset"], t)) for t in row["accessors"]]
        if all(accessors):
            observed = accessors[0]["windows"]["managed"]
            require(all(a["windows"]["managed"] == observed for a in accessors), row["name"])
            row["windows"]["managed"] = observed
            row["behavior"] = "managed property tested"
    return len(methods_by_token)


def link_enum_layout(rows, samples):
    values = {}
    targets = {}
    for row in rows:
        owner, _, field = row["name"].partition("::")
        key = row["asset"], owner
        if row["kind"] == "type" or field == "value__":
            targets[key, row["kind"]] = row
        if row["behavior"] != "enum value tested":
            continue
        record, = row["windows"]["records"]
        prefix, separator, number = record.partition("#/")
        require(prefix == "roundtrip.json" and separator and number.isdecimal(), record)
        sample = samples[int(number)]
        require((sample["file"], sample["type"], sample["field"], sample["status"]) ==
                (Path(key[0]).stem, owner, field, "enum"), record)
        constant = row["defaultValue"]
        kind = constant["type"]
        expected = int.from_bytes(bytes.fromhex(constant["hex"]), "little", signed=kind.startswith("Int"))
        require(kind == targets[key, "field"]["signature"] and str(expected) == sample["encoded"], row["name"])
        values.setdefault(key, []).append(record)
    for key, records in values.items():
        for kind in ("type", "field"):
            row = targets[key, kind]
            require(row["behavior"] == "pending" and len(set(records)) == len(records), row["name"])
            row["windows"]["enumValues"] = records
            row["behavior"] = "enum numeric representation tested"
    return len(values)


def link_protocol(public, domains):
    require(public["commit"] == domains["commit"], "Stale protocol observations")
    core, = (asset for asset in public["references"] if asset.endswith("/CefSharp.Core.dll"))
    require(public["references"][core] == domains["reference"], "Different DevTools reference")
    index = {(r["asset"], r["token"]): r for r in public["declarations"]}
    for domain, entries in domains["domains"].items():
        for i, entry in enumerate(entries):
            if entry["protocol"] != "observed":
                continue
            row = index[core, entry["token"]]
            require(row["behavior"] == "proxy only" and (row["name"], row["kind"]) == (entry["name"], entry["kind"])
                    and entry["hosts"], (entry["token"], "Invalid protocol observation"))
            row["behavior"] = "OffScreen protocol observed"
            row["protocol"] = dict(record=f"behavior-coverage.devtools.json#/domains/{domain}/{i}", hosts=entry["hosts"])

    reasons = {"type": "No construction, layout or lifecycle observation",
               "property": "No linked property observation for all public accessors",
               "event": "No linked subscription and delivery observation",
               "field": "No linked value or layout observation",
               "runtime declaration": "Runtime body located without a linked behavior assertion",
               "possible runtime path": "Static path to Runtime lacks a linked effect",
               "no path observed": "No Runtime path observed, managed endpoint or dynamic dispatch unconfirmed",
               "signature pending": "Unique implementation signature not resolved"}
    for row in public["declarations"]:
        if row["behavior"] == "pending":
            row["reason"] = reasons[row["windows"]["static"] if row["kind"] == "method" else row["kind"]]
    public["evidenceCounts"] = dict(Counter(r["behavior"] for r in public["declarations"]))
    public["methodEvidence"] = dict(Counter(r["behavior"] for r in public["declarations"] if r["kind"] == "method"))
    public["pendingReasons"] = dict(Counter(r["reason"] for r in public["declarations"] if "reason" in r))


def main(root, commit):
    comparison = compare(read(root / "shared-comparison.json")["runs"])
    require(comparison["commit"] == commit, "Stale shared evidence")
    sources = {}
    for path in root.rglob("runtime-findings.json"):
        gaps = read(path)
        require(gaps["commit"] == commit and gaps["rid"] not in sources, path)
        check(gaps, read(PROFILE / "runtime-method-gaps.json"))
        sources[gaps["rid"]] = gaps, path.with_name("member-inventory.json")
    require(set(sources) == set(VERSIONS["cef"]["distributions"]), "Missing Runtime evidence")
    verify_references(sources)
    _, path = sources["win-x64"]
    inventory = read(path)
    report = summarize(inventory, sources, comparison["runs"])
    public = declarations(inventory, report, read(path.parent / "public-data/paths.json"))
    domains = devtools_coverage.compare_domains(PROFILE, report, public)
    samples = read(path.parent / "public-data/roundtrip.json")
    require(link_enum_layout(public["declarations"], samples) == 296, "Incomplete enum evidence")
    paired = {}
    for item in root.rglob("official-results/managed.json"):
        record = read(item.with_name("shared-offscreen.json"))
        rid = record["rid"]
        require(rid not in paired and record["commit"] == commit, "Duplicate or stale managed evidence")
        for name in ("managed.json", "models.json", "domains.json"):
            require(read(item.with_name(name)) == read(item.parents[1] / "results" / name), f"{rid}: {name}")
        paired[rid] = item
    require(set(paired) == {rid for rid in sources if rid.startswith("win-")}, "Missing Windows evidence")
    official = paired["win-x64"]
    replacement = official.parents[1] / "results/managed.json"
    for source in (official, replacement):
        require(read(source.with_name("shared-offscreen.json"))["commit"] == commit, "Stale managed run")
    observations = read(official)
    require(len(observations) == 206 and link_managed(public["declarations"], observations, read(replacement)) == 173,
            "Incomplete managed method comparisons")
    require(sum(r["behavior"] == "managed property tested" for r in public["declarations"]) == 60,
            "Incomplete event properties")
    link_constants(public["declarations"], read(path.parent / "public-data/constants.json"))
    for name, link, expected in (("models", link_models, (11, 88)), ("domains", link_domains, 57)):
        left = read(official.with_name(name + ".json"))
        right = read(replacement.with_name(name + ".json"))
        require(link(public["declarations"], left, right) == expected, "Incomplete " + name)
    designer = path.parent / "public-data/designer.json"
    if designer.exists():
        link_designer(public["declarations"], read(designer))
    link_protocol(public, domains)
    for field in ("evidenceCounts", "methodEvidence", "pendingReasons"):
        report[field] = public[field]
    (root / "behavior-coverage.declarations.json").write_text(json.dumps(public, indent=2), encoding="utf-8")
    report["declarationCounts"] = public["groups"]
    report["linkedDeclarations"] = public["linked"]
    report["windowsStatic"] = public["static"]
    report["windowsSamples"] = public["samples"]
    report["windowsSerialization"] = public["serialization"]
    (root / "behavior-coverage.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    backlog = dict(commit=commit, hosts=outstanding(report), runtime={
        rid: dict(candidates=data["candidates"], unmatched=data["unmatched"], direct=data["direct"],
                  unresolved=data["unresolved"]) for rid, (data, _) in sorted(sources.items())})
    (root / "behavior-coverage.outstanding.json").write_text(json.dumps(backlog, indent=2), encoding="utf-8")
    (root / "behavior-coverage.devtools.json").write_text(json.dumps(domains, indent=2), encoding="utf-8")
    (root / "behavior-coverage.md").write_text(markdown(report) + "\n" + devtools_coverage.markdown(domains), encoding="utf-8")


if __name__ == "__main__":
    main(Path(sys.argv[1]), sys.argv[2])
