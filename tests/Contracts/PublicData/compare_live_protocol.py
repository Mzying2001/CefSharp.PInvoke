"""Compare isolated OffScreen protocol calls without equating process-specific values."""

from base64 import b64decode
from hashlib import sha1, sha256
import json
from pathlib import Path
import sys
from urllib.parse import urlsplit


SMART_CARD_UNAVAILABLE = {
    "Enable", "Disable", "ReportEstablishContextResult", "ReportReleaseContextResult",
    "ReportListReadersResult", "ReportGetStatusChangeResult", "ReportBeginTransactionResult",
    "ReportPlainResult", "ReportConnectResult", "ReportDataResult", "ReportStatusResult", "ReportError",
}
BLUETOOTH_UNAVAILABLE = {
    "Enable", "SetSimulatedCentralState", "Disable", "SimulatePreconnectedPeripheral", "SimulateAdvertisement",
    "SimulateGATTOperationResponse", "SimulateCharacteristicOperationResponse", "SimulateDescriptorOperationResponse",
    "SimulateGATTDisconnection", "AddService", "AddCharacteristic", "AddDescriptor",
    "RemoveDescriptor", "RemoveCharacteristic", "RemoveService",
}
LEAK_ERROR = {"code": -32000, "message": "Failed to run leak detection"}
CAPABILITY_ERRORS = {
    "DOM.HighlightRect": -32602, "Target.CreateTarget": -32000,
    **dict.fromkeys((
        "Storage.ClearPrivateVerificationTokens", "Storage.DeletePrivateVerificationToken",
        "Page.AddCompilationCache", "Network.ReplayXHR", "Audits.GetEncodedResponse", "WebAudio.GetRealtimeData",
        "Target.AttachToBrowserTarget", "Target.CreateBrowserContext", "Target.DisposeBrowserContext",
        "Target.AutoAttachRelated", "Target.GetDevToolsTarget", "Target.OpenDevTools", "Extensions.TriggerAction",
        "Extensions.LoadUnpacked", "Extensions.Uninstall", "Cast.StartTabMirroring", "Cast.StopCasting",
        "Browser.AddMockCamera", "Browser.GetWindowBounds", "Browser.SetWindowBounds", "Browser.SetContentsSize",
        "Browser.SetGlobalPrivacyControl", "Emulation.AddScreen", "Emulation.UpdateScreen",
        "Emulation.RemoveScreen", "Emulation.SetPrimaryScreen", "LayerTree.CompositingReasons",
        "LayerTree.LoadSnapshot", "LayerTree.MakeSnapshot", "LayerTree.ProfileSnapshot",
        "LayerTree.ReleaseSnapshot", "LayerTree.ReplaySnapshot", "LayerTree.SnapshotCommandLog",
        "Debugger.ContinueToLocation", "Debugger.GetStackTrace", "Debugger.RestartFrame",
        "Debugger.SetBlackboxedRanges", "Debugger.SetBreakpointOnFunctionCall", "Debugger.SetReturnValue",
        "Debugger.SetVariableValue", "Debugger.StepInto", "Debugger.StepOut", "Debugger.StepOver",
    ), -32000),
    **dict.fromkeys((
        "Page.HandleJavaScriptDialog", "Network.StreamResourceContent", "WebMCP.InvokeTool",
        "WebMCP.CancelInvocation", "Target.ActivateTarget", "Target.AttachToTarget", "Target.CloseTarget",
        "Target.ExposeDevToolsProtocol", "Target.DetachFromTarget", "SystemInfo.GetFeatureState",
        "FedCm.SelectAccount", "FedCm.ClickDialogButton", "FedCm.OpenUrl", "FedCm.DismissDialog",
        "DigitalCredentials.SetVirtualWalletBehavior", "DeviceAccess.SelectPrompt", "DeviceAccess.CancelPrompt",
        "Cast.StartDesktopMirroring", "Browser.CancelDownload", "Browser.GetHistogram",
        "Debugger.DisassembleWasmModule", "Debugger.NextWasmDisassemblyChunk",
    ), -32602),
    **dict.fromkeys((
        "Tethering.Bind", "Tethering.Unbind", "PWA.GetOsAppState", "PWA.Install", "PWA.Uninstall", "PWA.Launch",
        "PWA.LaunchFilesInApp", "PWA.OpenCurrentPageInApp", "PWA.ChangeAppUserSettings",
        "HeadlessExperimental.BeginFrame",
    ), -32601),
    **dict.fromkeys((
        "Extensions.GetStorageItems", "Extensions.RemoveStorageItems", "Extensions.ClearStorageItems",
        "Extensions.SetStorageItems", "Autofill.Trigger",
    ), -32600),
}
CAPABILITY_RESULTS = {
    "Browser.Close": {}, "Browser.CrashGpuProcess": {},
    "Storage.ClearTrustTokens": {"didDeleteTokens": False},
    "Storage.RunBounceTrackingMitigations": {"deletedSites": []},
    "Page.GetAdScriptAncestry": {},
    "Network.DeleteDeviceBoundSession": {},
    "Target.SetAutoAttach": {},
    "Target.SetRemoteLocations": {},
    "Cast.SetSinkToUse": {},
    "Browser.SetPermission": {},
    "Browser.SetDownloadBehavior": {},
    "Browser.SetDockTile": {},
    "Browser.AddPrivacySandboxEnrollmentOverride": {},
    "Autofill.SetAddresses": {},
}
RECORDING_CALLS = {"Page.StartScreenRecording", "Page.StopScreenRecording"}
CAPABILITY_CALLS = CAPABILITY_ERRORS.keys() | CAPABILITY_RESULTS.keys() | RECORDING_CALLS
REJECTED = {
    **CAPABILITY_ERRORS,
    "Memory.GetDOMCountersForLeakDetection": -32000,
    **{f"SmartCardEmulation.{operation}": -32601 for operation in SMART_CARD_UNAVAILABLE},
    "IndexedDB.RequestDatabaseNames": -32602, "CacheStorage.RequestCacheNames": -32602,
    "Storage.GetStorageKey": -32602, "DOM.HighlightNode": -32602,
    **{f"BluetoothEmulation.{operation}": -32601 for operation in BLUETOOTH_UNAVAILABLE},
    "Network.GetResponseBody": -32000, "Storage.SetPrivateVerificationTokensTracking": -32000,
    **dict.fromkeys(("HeapProfiler.GetSamplingProfile", "Target.GetBrowserContexts", "SystemInfo.GetInfo",
                     "SystemInfo.GetProcessInfo", "Browser.GetWindowForTarget", "Browser.GetGlobalPrivacyControl",
                     "DOM.GetImplicitAnchorCandidates", "Storage.GetPrivateVerificationTokens",
                     "Storage.GetPrivateVerificationTokensIssuerConfigs", "CSS.TakeComputedStyleUpdates",
                     "FindInPage.FindNext", "FindInPage.FindPrev", "Extensions.GetExtensions",
                     "DOM.Focus", "Browser.GetBrowserCommandLine"), -32000)
}

RENDERING_CALLS = {
    "FindInPage.FindFirst", "DeviceOrientation.SetDeviceOrientationOverride", "EventBreakpoints.SetInstrumentationBreakpoint",
    "EventBreakpoints.RemoveInstrumentationBreakpoint", "DOMDebugger.SetXHRBreakpoint", "DOMDebugger.RemoveXHRBreakpoint",
    "DOMDebugger.SetBreakOnCSPViolation", "Debugger.SetBlackboxExecutionContexts", "PerformanceTimeline.Enable",
    "Log.StartViolationsReport", "Security.SetIgnoreCertificateErrors", "Page.SetFontFamilies",
    "Page.SetFontSizes", "Page.SetWebLifecycleState", "Page.SetSPCTransactionMode",
    "Page.SetRPHRegistrationMode", "Page.ProduceCompilationCache", "Overlay.HighlightNode",
    "Overlay.HighlightQuad", "Overlay.HighlightRect", "Overlay.HighlightSourceOrder",
    "Overlay.SetInspectMode", "Overlay.SetShowGridOverlays", "Overlay.SetShowFlexOverlays",
    "Overlay.SetShowScrollSnapOverlays", "Overlay.SetShowContainerQueryOverlays", "Overlay.SetShowInspectedElementAnchor",
    "Overlay.SetShowIsolatedElements", "Overlay.GetGridHighlightObjectsForTest", "Network.EmulateNetworkConditionsByRule",
    "CSS.TrackComputedStyleUpdates", "DOM.ForceShowInterest", "BackgroundService.StartObserving",
    "BackgroundService.SetRecording", "BackgroundService.ClearEvents", "BackgroundService.StopObserving",
    "Emulation.SetDevicePostureOverride", "Emulation.SetDisplayFeaturesOverride", "Emulation.SetSensorOverrideEnabled",
    "Emulation.SetSensorOverrideReadings", "Emulation.GetOverriddenSensorInformation", "Emulation.SetPressureSourceOverrideEnabled",
    "Emulation.SetPressureStateOverride", "Emulation.SetScriptExecutionDisabled", "Memory.SetPressureNotificationsSuppressed",
    "Memory.SimulatePressureNotification",
}

SOCKET_EVENTS = (
    "Network.webSocketCreated", "Network.webSocketWillSendHandshakeRequest", "Network.webSocketHandshakeResponseReceived",
    "Network.webSocketFrameSent", "Network.webSocketFrameReceived", "Network.webSocketClosed",
)

PAGE_FIELDS = {
    "DOM.adRelatedStateUpdated": "nodeId",
    "Storage.privateVerificationTokensUpdated": None,
    "Emulation.screenOrientationLockChanged": "orientation.angle",
    "Network.trustTokenOperationDone": "requestId",
    "Network.responseReceivedEarlyHints": "requestId",
    "Network.reportingApiReportUpdated": "report.id",
    "Network.reportingApiEndpointsChangedForOrigin": "origin",
    "Network.reportingApiReportAdded": "report.id",
    "Network.webSocketFrameError": "requestId",
    "Page.backForwardCacheNotUsed": "loaderId",
    "Network.requestServedFromCache": "requestId",
    "Autofill.addressFormFilled": "filledFields.0.fieldId",
    "Input.dragIntercepted": "data.dragOperationsMask",
    "Inspector.targetCrashed": "",
    "Inspector.targetReloadedAfterCrash": "",
    "Target.targetCrashed": "targetId",
    "Overlay.screenshotRequested": "viewport.width",
    "Overlay.inspectModeCanceled": "",
    "Network.webTransportCreated": "transportId",
    "Network.webTransportConnectionEstablished": "transportId",
    "Network.webTransportClosed": "transportId",
    "Browser.downloadWillBegin": "guid",
    "Browser.downloadProgress": "guid",
    "WebMCP.toolsAdded": "tools.0.name",
    "WebMCP.toolsRemoved": "tools.0.name",
    "WebMCP.toolInvoked": "invocationId",
    "WebMCP.toolResponded": "invocationId",
    "CSS.computedStyleUpdated": "nodeId",
    "CSS.fontsUpdated": "",
    "CSS.styleSheetChanged": "styleSheetId",
    "DOM.affectedByStartingStylesFlagUpdated": "nodeId",
    "DOM.distributedNodesUpdated": "insertionPointId",
    "Network.resourceChangedPriority": "requestId",
    "Preload.prerenderStatusUpdated": "pipelineId",
    "Page.windowOpen": "windowName",
    "Page.javascriptDialogOpening": "message",
    "Page.javascriptDialogClosed": "frameId",
    "Debugger.scriptFailedToParse": "scriptId",
    "DOM.inlineStyleInvalidated": "nodeIds.0",
    "Emulation.virtualTimeBudgetExpired": "",
    "Media.playerErrorsRaised": "playerId",
    "Media.playerEventsAdded": "playerId",
    "Media.playerMessagesLogged": "playerId",
    "Media.playerPropertiesChanged": "playerId",
    "Overlay.inspectNodeRequested": "backendNodeId",
    "Overlay.nodeHighlightRequested": "nodeId",
    "Page.documentOpened": "frame.id",
    "Page.frameResized": "",
    "Target.attachedToTarget": "sessionId",
    "Target.detachedFromTarget": "sessionId",
    "Target.receivedMessageFromTarget": "sessionId",
    "Target.targetDestroyed": "targetId",
    "Target.targetInfoChanged": "targetInfo.targetId",
    "CSS.mediaQueryResultChanged": "",
    "DOM.topLayerElementsUpdated": "",
    "HeapProfiler.resetProfiles": "",
    "Runtime.executionContextsCleared": "",
    "Network.policyUpdated": "",
    "Runtime.exceptionRevoked": "exceptionId",
    "Runtime.inspectRequested": "object.objectId",
    "DOM.adoptedStyleSheetsModified": "nodeId",
    "DOM.childNodeCountUpdated": "nodeId",
    "DOM.pseudoElementAdded": "pseudoElement.nodeId",
    "DOM.pseudoElementRemoved": "pseudoElementId",
    "DOM.scrollableFlagUpdated": "nodeId",
    "DOM.setChildNodes": "parentId",
    "Page.frameRequestedNavigation": "frameId",
    "Page.frameSubtreeWillBeDetached": "frameId",
    "Preload.ruleSetUpdated": "ruleSet.id",
    "Preload.ruleSetRemoved": "id",
    "Preload.prefetchStatusUpdated": "pipelineId",
    "Preload.preloadingAttemptSourcesUpdated": "loaderId",
    "Preload.preloadEnabledStateUpdated": "disabledByPreference",
    "PerformanceTimeline.timelineEventAdded": "event.frameId",
    "Performance.metrics": "title",
    "LayerTree.layerTreeDidChange": "layers.0.layerId",
    "Security.visibleSecurityStateChanged": "visibleSecurityState.securityStateIssueIds.0",
    "Accessibility.loadComplete": "root.nodeId",
    "Accessibility.nodesUpdated": "nodes.0.nodeId",
    "Audits.issueAdded": "issue.code",
    "HeapProfiler.reportHeapSnapshotProgress": "total",
    "Log.entryAdded": "entry.text",
    "Media.playerCreated": "player.playerId"
}
LIVE_EVENTS = {
    "Profiler.preciseCoverageDeltaUpdate",
    "Network.deviceBoundSessionEventOccurred",
    "DeviceAccess.deviceRequestPrompted",
    "Inspector.detached", "Page.compilationCacheProduced",
    "FedCm.dialogShown", "FedCm.dialogClosed", "Network.deviceBoundSessionsAdded", "Network.signedExchangeReceived",
    *PAGE_FIELDS, "Cast.sinksUpdated",
    "WebAuthn.credentialAdded", "WebAuthn.credentialAsserted", "WebAuthn.credentialUpdated", "WebAuthn.credentialDeleted",
    "Page.screencastFrame", "Page.screencastVisibilityChanged", "Tracing.bufferUsage",
    "Tracing.dataCollected", "Tracing.tracingComplete",
    *SOCKET_EVENTS,
    "BackgroundService.recordingStateChanged", "BackgroundService.backgroundServiceEventReceived",
    "DOM.attributeRemoved", "DOM.childNodeInserted", "DOM.childNodeRemoved", "DOM.documentUpdated", "DOM.characterDataModified",
    "CSS.styleSheetAdded", "CSS.styleSheetRemoved", "Runtime.executionContextCreated", "Runtime.executionContextDestroyed",
    "Runtime.bindingCalled", "Runtime.consoleAPICalled",
    "Runtime.exceptionThrown", "Debugger.scriptParsed", "Debugger.paused", "Debugger.resumed",
    "Profiler.consoleProfileStarted", "Profiler.consoleProfileFinished",
    "Animation.animationCreated", "Animation.animationStarted", "Animation.animationUpdated", "Animation.animationCanceled",
    "HeapProfiler.addHeapSnapshotChunk", "HeapProfiler.heapStatsUpdate", "HeapProfiler.lastSeenObjectId",
    "Page.frameAttached", "Page.frameDetached", "Page.frameNavigated", "Page.loadEventFired",
    "Page.domContentEventFired", "Page.frameStartedLoading", "Page.frameStoppedLoading", "Page.lifecycleEvent",
    "DOM.shadowRootPushed", "Page.fileChooserOpened",
    "Network.requestWillBeSent", "Network.loadingFinished", "Network.responseReceived", "Network.dataReceived", "Network.loadingFailed",
    "DOMStorage.domStorageItemAdded", "DOMStorage.domStorageItemUpdated", "DOMStorage.domStorageItemRemoved",
    "DOMStorage.domStorageItemsCleared", "Page.navigatedWithinDocument", "Page.frameStartedNavigating",
    "Network.eventSourceMessageReceived", "Network.requestWillBeSentExtraInfo", "Network.responseReceivedExtraInfo",
    "Fetch.requestPaused", "Fetch.authRequired",
    "ServiceWorker.workerRegistrationUpdated", "ServiceWorker.workerVersionUpdated", "ServiceWorker.workerErrorReported",
    "Storage.indexedDBListUpdated", "Storage.indexedDBContentUpdated",
    "Storage.cacheStorageListUpdated", "Storage.cacheStorageContentUpdated",
    "Storage.storageBucketCreatedOrUpdated", "Storage.storageBucketDeleted",
    "WebAudio.contextWillBeDestroyed", "WebAudio.audioListenerWillBeDestroyed",
    "WebAudio.audioNodeWillBeDestroyed", "WebAudio.audioParamWillBeDestroyed",
    "WebAudio.contextCreated", "WebAudio.contextChanged", "WebAudio.audioListenerCreated", "WebAudio.audioNodeCreated",
    "WebAudio.audioParamCreated", "WebAudio.nodesConnected", "WebAudio.nodesDisconnected",
    "WebAudio.nodeParamConnected", "WebAudio.nodeParamDisconnected",
}
EVENT_PAGE = "data:text/html,<title>Next</title><main>next-fixture</main>"
STORAGE_UPDATES = {
    "WebAuthn.SetUserVerified", "WebAuthn.SetAutomaticPresenceSimulation", "WebAuthn.SetResponseOverrideBits",
    "WebAuthn.SetCredentialProperties", "WebAuthn.RemoveCredential", "WebAuthn.ClearCredentials", "WebAuthn.RemoveVirtualAuthenticator",
    "Page.StartScreencast", "Page.ScreencastFrameAck", "Page.StopScreencast",
    "Tracing.Start", "Tracing.RecordClockSyncMarker", "Tracing.End",
    "ServiceWorker.StartWorker", "ServiceWorker.StopWorker", "ServiceWorker.DeliverPushMessage",
    "ServiceWorker.DispatchSyncEvent", "ServiceWorker.DispatchPeriodicSyncEvent", "ServiceWorker.SetForceUpdateOnPageLoad",
    "ServiceWorker.UpdateRegistration", "ServiceWorker.SkipWaiting", "ServiceWorker.Unregister",
    "Storage.TrackIndexedDBForStorageKey", "Storage.UntrackIndexedDBForStorageKey",
    "Storage.TrackCacheStorageForStorageKey", "Storage.UntrackCacheStorageForStorageKey",
    "Storage.SetStorageBucketTracking", "Storage.DeleteStorageBucket", "CacheStorage.DeleteEntry",
}
STORAGE_CALLS = STORAGE_UPDATES | {
    "Network.LoadNetworkResource", "FileSystem.GetDirectory",
    "WebAuthn.AddVirtualAuthenticator", "WebAuthn.AddCredential", "WebAuthn.GetCredentials", "WebAuthn.GetCredential",
    "Tracing.RequestMemoryDump",
    "Memory.PrepareForLeakDetection",
    "CacheStorage.RequestCachedResponse",
    "Network.GetRequestPostData", "Network.GetResponseBody", "Network.SearchInResponseBody", "Network.SetCookie",
    "Network.SetCookies", "Storage.SetCookies", "Network.DeleteCookies", "DOMStorage.SetDOMStorageItem",
    "DOMStorage.GetDOMStorageItems", "DOMStorage.RemoveDOMStorageItem", "DOMStorage.Clear",
    "IndexedDB.RequestDatabaseNames", "IndexedDB.RequestDatabase", "IndexedDB.GetMetadata", "IndexedDB.RequestData",
    "IndexedDB.DeleteObjectStoreEntries", "IndexedDB.ClearObjectStore", "IndexedDB.DeleteDatabase",
    "CacheStorage.RequestCacheNames", "CacheStorage.RequestEntries", "CacheStorage.DeleteCache", "Storage.ClearDataForOrigin",
    "Fetch.ContinueRequest", "Fetch.FulfillRequest", "Fetch.FailRequest", "Fetch.GetResponseBody",
    "Fetch.ContinueResponse", "Fetch.TakeResponseBodyAsStream", "Fetch.ContinueWithAuth", "IO.Read", "IO.Close",
    "Storage.ClearDataForStorageKey", "Storage.OverrideQuotaForOrigin", "Page.Navigate", "Page.NavigateToHistoryEntry",
    "Page.GetResourceContent", "Page.SearchInResource", "Page.Reload", "Page.SetDocumentContent",
}
RULE_EDITS = {
    "CSS.SetMediaText": ("media", "print"),
    "CSS.SetKeyframeKey": ("keyText", "20%"),
    "CSS.SetPropertyRulePropertyName": ("propertyName", "--new"),
    "CSS.SetContainerQueryConditionText": ("containerQuery", "(width > 3px)"),
    "CSS.SetSupportsText": ("supports", "(display: flex)"),
    "CSS.SetScopeText": ("scope", "(body)"),
}
GESTURES = {
    "Input.DispatchDragEvent", "Input.EmulateTouchFromMouseEvent", "Input.SynthesizeTapGesture",
    "Input.SynthesizeScrollGesture", "Input.SynthesizePinchGesture",
}
DOCUMENT_CALLS = {
    *GESTURES, "Runtime.TerminateExecution", "Page.WaitForDebugger", "Page.Close",
    *RULE_EDITS,
    "DOM.GetElementByRelation", "DOM.PushNodeByPathToFrontend", "DOM.SetTextMarker", "CSS.ForcePositionTryOption",
    "Debugger.Pause", "Debugger.SetInstrumentationBreakpoint", "Emulation.SetVirtualTimePolicy", "CSS.SetNavigationText",
    "DOM.SetNodeName", "DOM.SetNodeValue", "DOM.PushNodesByBackendIdsToFrontend", "DOM.RequestNode",
    "DOM.GetFrameOwner", "DOM.ForceShowPopover", "DOM.SetFileInputFiles", "DOM.GetFileInfo",
    "CSS.AddRule", "CSS.SetStyleTexts", "CSS.GetLocationForSelector", "CSS.SetRuleSelector",
    "CSS.SetEffectivePropertyValueForNode", "DOM.GetNodesForSubtreeByStyle", "DOMSnapshot.CaptureSnapshot",
    "Accessibility.GetChildAXNodes", "DOMDebugger.GetEventListeners", "Runtime.AwaitPromise",
    "Runtime.QueryObjects", "Runtime.GetExceptionDetails", "Profiler.SetSamplingInterval",
    "Emulation.SetDeviceMetricsOverride", "Input.DispatchMouseEvent", "Input.DispatchKeyEvent", "Input.DispatchTouchEvent",
    "Animation.SetPaused", "Animation.SeekAnimations", "Animation.GetCurrentTime", "Animation.SetTiming",
    "Animation.ResolveAnimation", "Animation.ReleaseAnimations", "HeapProfiler.StartTrackingHeapObjects",
    "HeapProfiler.TakeHeapSnapshot", "HeapProfiler.GetHeapObjectId", "HeapProfiler.GetObjectByHeapObjectId",
    "HeapProfiler.AddInspectedHeapObject", "HeapProfiler.StopTrackingHeapObjects",
    "Debugger.GetScriptSource", "Debugger.SearchInContent", "Debugger.GetPossibleBreakpoints",
    "Debugger.SetBreakpoint", "Debugger.EvaluateOnCallFrame", "Debugger.Resume",
    "DOMDebugger.SetDOMBreakpoint", "DOMDebugger.RemoveDOMBreakpoint",
    "DOMDebugger.SetEventListenerBreakpoint", "DOMDebugger.RemoveEventListenerBreakpoint",
}


def validate_credential(credential, count, name="fixture"):
    if (credential["rpId"] != "localhost" or credential["isResidentCredential"] is not True or
            credential["userName"] != name or credential["userDisplayName"] != name.capitalize() or
            credential["signCount"] != count or b64decode(credential["userHandle"], validate=True) != b"fixture-user" or
            not b64decode(credential["credentialId"], validate=True)):
        raise ValueError("Virtual credential fields")
    return credential["credentialId"]


def authenticator_event_values(bodies):
    names = ("WebAuthn.credentialAdded", "WebAuthn.credentialAsserted", "WebAuthn.credentialUpdated", "WebAuthn.credentialDeleted")
    added, asserted, updated, removed = (bodies[q] for q in names)
    key = validate_credential(added["credential"], 1)
    if (not added["authenticatorId"] or any(bodies[q]["authenticatorId"] != added["authenticatorId"] for q in names) or
            validate_credential(asserted["credential"], 2) != key or validate_credential(updated["credential"], 2, "renamed") != key or
            removed["credentialId"] != key):
        raise ValueError("Virtual authenticator events")
    return dict.fromkeys(names, key)


def timeline_event_values(bodies):
    frame = bodies["Page.screencastFrame"]
    image = b64decode(frame["data"], validate=True)
    metadata = frame["metadata"]
    usage = bodies["Tracing.bufferUsage"]
    events = bodies["Tracing.dataCollected"]["value"]
    if (bodies["Page.screencastVisibilityChanged"] != {"visible": True} or frame["sessionId"] <= 0 or
            not image.startswith(b"\x89PNG\r\n\x1a\n") or image[12:16] != b"IHDR" or
            not 0 < int.from_bytes(image[16:20], "big") <= 160 or not 0 < int.from_bytes(image[20:24], "big") <= 120 or
            min(metadata["deviceWidth"], metadata["deviceHeight"], metadata["pageScaleFactor"]) <= 0 or
            not 0 <= usage["percentFull"] <= 1 or usage["percentFull"] != usage["value"] or
            not any(item["name"] == "fixture-trace" and item["cat"] == "blink.user_timing" and item["ph"] == "I"
                    for item in events) or bodies["Tracing.tracingComplete"] != {"dataLossOccurred": False}):
        raise ValueError("Screencast or tracing payload")
    return {
        "Page.screencastFrame": str(frame["sessionId"]) + ":" + sha256(image).hexdigest().upper(),
        "Page.screencastVisibilityChanged": "visible",
        "Tracing.bufferUsage": str(usage["percentFull"]).upper().removesuffix(".0"),
        "Tracing.dataCollected": "fixture-trace",
        "Tracing.tracingComplete": "complete",
    }


def socket_event_values(bodies, origin):
    created, opening, handshake, sent, received, closed = (bodies[name] for name in SOCKET_EVENTS)
    request_id = created["requestId"]
    times = [body["timestamp"] for body in (opening, handshake, sent, received, closed)]
    headers = opening["request"]["headers"]
    key = headers["Sec-WebSocket-Key"]
    response = handshake["response"]
    accept = sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()
    if (not request_id or any(bodies[name]["requestId"] != request_id for name in SOCKET_EVENTS) or
            created["url"] != "ws" + origin[4:] + "/echo" or times[0] <= 0 or times != sorted(times) or
            headers["Origin"] != origin or headers["Upgrade"] != "websocket" or len(b64decode(key, validate=True)) != 16 or
            response["status"] != 101 or response["requestHeaders"] != headers or
            b64decode(response["headers"]["Sec-WebSocket-Accept"], validate=True) != accept or
            sent["response"] != {"opcode": 1, "mask": True, "payloadData": "fixture request"} or
            received["response"] != {"opcode": 1, "mask": False, "payloadData": "fixture response"}):
        raise ValueError("Loopback WebSocket exchange")
    return dict.fromkeys(SOCKET_EVENTS, request_id)


def loopback_event_values(bodies, frame):
    added = bodies["DOMStorage.domStorageItemAdded"]
    updated = bodies["DOMStorage.domStorageItemUpdated"]
    removed = bodies["DOMStorage.domStorageItemRemoved"]
    cleared = bodies["DOMStorage.domStorageItemsCleared"]
    origin = added["storageId"]["securityOrigin"]
    address = urlsplit(origin)
    exchange = bodies["Network.signedExchangeReceived"]
    outer = exchange["info"]["outerResponse"]
    exchange_error = "Stream ended while reading signed exchange header."
    if (not exchange["requestId"] or outer["url"] != origin + "/truncated.sxg" or outer["status"] != 200 or
            outer["headers"]["Content-Type"] != "application/signed-exchange;v=b3" or
            outer["headers"]["Content-Length"] != "8" or exchange["info"]["errors"] != [{"message": exchange_error}]):
        raise ValueError("Truncated signed exchange")
    storage = {"securityOrigin": origin, "storageKey": origin + "/", "isLocalStorage": True}
    if bodies["BackgroundService.recordingStateChanged"] != {"isRecording": True, "service": "backgroundSync"}:
        raise ValueError("Background sync recording")
    registration, = bodies["ServiceWorker.workerRegistrationUpdated"]["registrations"]
    sync = bodies["BackgroundService.backgroundServiceEventReceived"]["backgroundServiceEvent"]
    if (sync["origin"] != origin + "/" or sync["storageKey"] != origin + "/" or sync["timestamp"] <= 0 or
            sync["serviceWorkerRegistrationId"] != registration["registrationId"] or sync["service"] != "backgroundSync" or
            sync["eventName"] != "Registered sync" or sync["instanceId"] != "fixture-sync"):
        raise ValueError("Background sync registration")
    version, = bodies["ServiceWorker.workerVersionUpdated"]["versions"]
    error = bodies["ServiceWorker.workerErrorReported"]["errorMessage"]
    if (not registration["registrationId"] or registration["scopeURL"] != origin + "/worker/" or registration["isDeleted"] or
            not version["versionId"] or version["scriptURL"] != origin + "/worker.js" or
            version["registrationId"] != registration["registrationId"] or version["status"] != "activated" or
            version["runningStatus"] != "running" or error["registrationId"] != registration["registrationId"] or
            error["versionId"] != version["versionId"] or error["sourceURL"] != version["scriptURL"] or
            "fixture-worker-error" not in error["errorMessage"] or error["lineNumber"] <= 0):
        raise ValueError("Service worker registration, version or script error")
    changes = ("Storage.indexedDBListUpdated", "Storage.indexedDBContentUpdated",
               "Storage.cacheStorageListUpdated", "Storage.cacheStorageContentUpdated")
    default_id = bodies[changes[0]]["bucketId"]
    info = bodies["Storage.storageBucketCreatedOrUpdated"]["bucketInfo"]
    if (not default_id or not info["id"] or info["id"] == default_id or
            info["bucket"] != {"storageKey": origin + "/", "name": "fixture"} or
            bodies["Storage.storageBucketDeleted"]["bucketId"] != info["id"] or
            any(bodies[q]["origin"] != origin or bodies[q]["storageKey"] != origin + "/" or
                bodies[q]["bucketId"] != default_id for q in changes) or
            bodies[changes[1]]["databaseName"] != "fixture" or bodies[changes[1]]["objectStoreName"] != "items" or
            bodies[changes[3]]["cacheName"] != "fixture"):
        raise ValueError("Storage change notification")
    paused = bodies["Fetch.requestPaused"]
    auth = bodies["Fetch.authRequired"]
    challenge = auth["authChallenge"]
    if (not paused["requestId"] or auth["requestId"] != paused["requestId"] or
            any(item["request"]["url"] != origin + "/intercept-auth" or item["request"]["method"] != "GET"
                or item["frameId"] != frame for item in (paused, auth)) or
            "responseStatusCode" in paused or challenge["source"] != "Server" or
            challenge["scheme"] != "basic" or challenge["realm"] != "fixture-auth"):
        raise ValueError("Fetch pause or authentication challenge")
    key = "event-fixture"
    fragment = bodies["Page.navigatedWithinDocument"]
    navigation = bodies["Page.frameStartedNavigating"]
    event = bodies["Network.eventSourceMessageReceived"]
    request = bodies["Network.requestWillBeSentExtraInfo"]
    response = bodies["Network.responseReceivedExtraInfo"]
    request_headers = {name.lower(): value for name, value in request["headers"].items()}
    response_headers = {name.lower(): value for name, value in response["headers"].items()}
    if (address.scheme != "http" or address.hostname != "127.0.0.1" or not address.port or
            added != {"storageId": storage, "key": key, "newValue": "first"} or
            updated != {"storageId": storage, "key": key, "oldValue": "first", "newValue": "second"} or
            removed != {"storageId": storage, "key": key} or cleared != {"storageId": storage} or
            fragment != {"frameId": frame, "url": origin + "/#fixture", "navigationType": "fragment"} or
            navigation["frameId"] != frame or navigation["url"] != origin + "/navigation-fixture" or
            navigation["navigationType"] != "differentDocument" or not navigation["loaderId"] or
            event["eventId"] != "7" or event["eventName"] != "fixture" or event["data"] != "loopback event" or
            event["timestamp"] <= 0 or not event["requestId"] or event["requestId"] == request["requestId"] or
            not request["requestId"] or request["requestId"] != response["requestId"] or
            request_headers.get("x-cef-fixture") != "extra-info" or response_headers.get("x-fixture-path") != "/payload" or
            response["statusCode"] != 200):
        raise ValueError("Loopback storage, navigation or network event payload")
    return {
        **socket_event_values(bodies, origin),
        **timeline_event_values(bodies),
        **authenticator_event_values(bodies),
        "BackgroundService.recordingStateChanged": "backgroundSync",
        "BackgroundService.backgroundServiceEventReceived": registration["registrationId"],
        "ServiceWorker.workerRegistrationUpdated": registration["registrationId"],
        "ServiceWorker.workerVersionUpdated": version["versionId"],
        "ServiceWorker.workerErrorReported": version["versionId"],
        **{q: default_id for q in changes},
        "Storage.storageBucketCreatedOrUpdated": info["id"],
        "Storage.storageBucketDeleted": info["id"],
        "Fetch.requestPaused": paused["requestId"],
        "Fetch.authRequired": auth["requestId"],
        "Network.signedExchangeReceived": exchange["requestId"] + ":" + exchange_error,
        "DOMStorage.domStorageItemAdded": key,
        "DOMStorage.domStorageItemUpdated": key,
        "DOMStorage.domStorageItemRemoved": key,
        "DOMStorage.domStorageItemsCleared": origin,
        "Page.navigatedWithinDocument": frame,
        "Page.frameStartedNavigating": navigation["loaderId"],
        "Network.eventSourceMessageReceived": event["requestId"],
        "Network.requestWillBeSentExtraInfo": request["requestId"],
        "Network.responseReceivedExtraInfo": response["requestId"],
    }


def audio_event_values(bodies):
    created = bodies["WebAudio.contextCreated"]["context"]
    changed = bodies["WebAudio.contextChanged"]["context"]
    listener = bodies["WebAudio.audioListenerCreated"]["listener"]
    node = bodies["WebAudio.audioNodeCreated"]["node"]
    parameter = bodies["WebAudio.audioParamCreated"]["param"]
    context = created["contextId"]
    source = bodies["WebAudio.nodesConnected"]["sourceId"]
    gain = node["nodeId"]
    param_id = parameter["paramId"]
    listener_id = listener["listenerId"]
    if (len({context, source, gain, param_id, listener_id}) != 5 or
            not all((context, source, gain, param_id, listener_id)) or
            created["contextType"] != "offline" or created["contextState"] != "suspended" or created["sampleRate"] != 48000 or
            changed != {**created, "contextState": "closed"} or
            any(item["contextId"] != context for item in (node, parameter, listener)) or
            node["nodeType"] != "Gain" or (node["numberOfInputs"], node["numberOfOutputs"]) != (1, 1) or
            parameter["nodeId"] != gain or parameter["paramType"] != "gain" or parameter["defaultValue"] != 1):
        raise ValueError("WebAudio context and node payload")
    destroyed = bodies["WebAudio.audioNodeWillBeDestroyed"]
    released = bodies["WebAudio.audioParamWillBeDestroyed"]
    if (bodies["WebAudio.contextWillBeDestroyed"] != {"contextId": context} or
            bodies["WebAudio.audioListenerWillBeDestroyed"] != {"contextId": context, "listenerId": listener_id} or
            destroyed["contextId"] != context or released["contextId"] != context or released["nodeId"] != listener_id):
        raise ValueError("WebAudio graph teardown")
    base_edge = {"contextId": context, "sourceId": source, "sourceOutputIndex": 0}
    node_edge = {**base_edge, "destinationId": gain, "destinationInputIndex": 0}
    parameter_edge = {**base_edge, "destinationId": param_id}
    if (any(bodies["WebAudio." + event] != node_edge for event in ("nodesConnected", "nodesDisconnected")) or
            any(bodies["WebAudio." + event] != parameter_edge for event in ("nodeParamConnected", "nodeParamDisconnected"))):
        raise ValueError("WebAudio graph connection payload")
    return {
        "WebAudio.contextWillBeDestroyed": context, "WebAudio.audioListenerWillBeDestroyed": listener_id,
        "WebAudio.audioNodeWillBeDestroyed": destroyed["nodeId"], "WebAudio.audioParamWillBeDestroyed": released["paramId"],
        "WebAudio.contextCreated": context, "WebAudio.contextChanged": context,
        "WebAudio.audioListenerCreated": listener_id, "WebAudio.audioNodeCreated": gain,
        "WebAudio.audioParamCreated": param_id, "WebAudio.nodesConnected": source,
        "WebAudio.nodesDisconnected": source, "WebAudio.nodeParamConnected": source, "WebAudio.nodeParamDisconnected": source,
    }


def page_event_values(bodies):
    values = {}
    for name, path in PAGE_FIELDS.items():
        value = bodies[name]
        if not path:
            if value != {}:
                raise ValueError(name)
            values[name] = "delivered"
            continue
        for field in path.split("."):
            value = value[int(field) if field.isdigit() else field]
        if value is None or isinstance(value, (list, dict)) or (type(value) is int and value <= 0 and name != "Input.dragIntercepted"):
            raise ValueError(name)
        values[name] = str(value)

    if bodies["Network.responseReceivedEarlyHints"]["headers"] != {"link": "</hint.js>; rel=preload; as=script"}:
        raise ValueError("Early hints preload")
    endpoints = bodies["Network.reportingApiEndpointsChangedForOrigin"]
    report = bodies["Network.reportingApiReportAdded"]["report"]
    updated_report = bodies["Network.reportingApiReportUpdated"]["report"]
    if (updated_report["id"] != report["id"] or updated_report["body"] != report["body"] or
            report["completedAttempts"] != 0 or updated_report["completedAttempts"] <= 0):
        raise ValueError("Reporting API delivery attempt")
    origin = endpoints["origin"]
    if (not origin.startswith("https://127.0.0.1:") or not origin.rsplit(":", 1)[1].isdigit() or
            endpoints["endpoints"] != [{"url": origin + "/receive", "groupName": "fixture"}] or
            report["initiatorUrl"] != origin + "/report" or report["destination"] != "fixture" or
            report["type"] != "csp-violation" or report["body"]["blockedURL"] != "inline" or
            report["body"]["disposition"] != "report" or report["body"]["documentURL"] != report["initiatorUrl"]):
        raise ValueError("Reporting API endpoint or report")
    handshake_error = bodies["Network.webSocketFrameError"]
    if (handshake_error["requestId"] == bodies["Network.webSocketCreated"]["requestId"] or
            handshake_error["timestamp"] <= 0 or
            handshake_error["errorMessage"] != "Error during WebSocket handshake: Unexpected response code: 200"):
        raise ValueError("Rejected WebSocket handshake")
    sinks = bodies["Cast.sinksUpdated"]["sinks"]
    history = bodies["Page.backForwardCacheNotUsed"]
    if (not isinstance(sinks, list) or history["frameId"] != bodies["Browser.downloadWillBegin"]["frameId"] or
            not any(reason["reason"] == "BackForwardCacheDisabled" for reason in history["notRestoredExplanations"])):
        raise ValueError("Cast sinks or history restoration")
    values["Cast.sinksUpdated"] = str(len(sinks))
    fields = bodies["Autofill.addressFormFilled"]["filledFields"]
    if ([(field["id"], field["value"]) for field in fields[:2]] != [("home", "1 Fixture Road"), ("city", "Fixture City")] or
            any(field["frameId"] != bodies["Browser.downloadWillBegin"]["frameId"] for field in fields) or
            bodies["Input.dragIntercepted"]["data"] != {"items": [], "dragOperationsMask": -1}):
        raise ValueError("Autofill fields or drag data")
    crash = bodies["Target.targetCrashed"]
    if (crash["status"] != "crashed" or not crash["errorCode"] or
            crash["targetId"] != bodies["Browser.downloadWillBegin"]["frameId"]):
        raise ValueError("Renderer target identity")
    orientation = bodies["Emulation.screenOrientationLockChanged"]
    if orientation["locked"] is not True or orientation["orientation"] != {"type": "landscapePrimary", "angle": 90}:
        raise ValueError("Landscape orientation lock")
    issuance = bodies["Network.trustTokenOperationDone"]
    issuer = bodies["Browser.downloadWillBegin"]["url"].removesuffix("/payload")
    if (issuance["status"] != "MissingIssuerKeys" or issuance["type"] != "Issuance" or
            issuance["topLevelOrigin"] != issuer or issuance["issuerOrigin"] != issuer or
            issuance["issuedTokenCount"] != 0 or not issuance["requestId"]):
        raise ValueError("Token issuance without keys")
    transport = bodies["Network.webTransportCreated"]
    endpoint = urlsplit(transport["url"])
    opened = bodies["Network.webTransportConnectionEstablished"]
    ended = bodies["Network.webTransportClosed"]
    if (endpoint.scheme != "https" or endpoint.hostname != "127.0.0.1" or not endpoint.port or endpoint.path != "/transport" or
            not transport["transportId"] == opened["transportId"] == ended["transportId"] or
            not 0 < transport["timestamp"] <= opened["timestamp"] <= ended["timestamp"] or
            bodies["Overlay.screenshotRequested"]["viewport"] != {"x": 10, "y": 10, "width": 130, "height": 90, "scale": 1}):
        raise ValueError("WebTransport lifecycle or screenshot region")
    download = bodies["Browser.downloadWillBegin"]
    progress = bodies["Browser.downloadProgress"]
    added_tool, = bodies["WebMCP.toolsAdded"]["tools"]
    removed_tool, = bodies["WebMCP.toolsRemoved"]["tools"]
    invocation = bodies["WebMCP.toolInvoked"]
    response = bodies["WebMCP.toolResponded"]
    if (download["guid"] != progress["guid"] or download["suggestedFilename"] != "fixture.txt" or
            not download["url"].endswith("/payload") or progress["state"] != "canceled" or
            progress["totalBytes"] != 16 or progress["receivedBytes"] != 0 or
            added_tool["name"] != "fixturetool" or invocation["toolName"] != added_tool["name"] or
            removed_tool != {"name": added_tool["name"], "frameId": added_tool["frameId"]} or
            invocation["frameId"] != added_tool["frameId"] or invocation["frameId"] != download["frameId"] or
            invocation["invocationId"] != response["invocationId"] or response["status"] != "Completed" or
            json.loads(invocation["input"]) != {"value": "fixture"} or
            response["output"] != {"content": [{"type": "text", "text": "fixture"}]}):
        raise ValueError("Denied download or WebMCP tool lifecycle")
    dialog = bodies["Page.javascriptDialogOpening"]
    closed = bodies["Page.javascriptDialogClosed"]
    window = bodies["Page.windowOpen"]
    prerender = bodies["Preload.prerenderStatusUpdated"]
    distributed, = bodies["DOM.distributedNodesUpdated"]["distributedNodes"]
    if (dialog["type"] != "alert" or dialog["message"] != "fixture dialog" or dialog["frameId"] != closed["frameId"] or
            closed["result"] is not False or closed["userInput"] or window["windowName"] != "fixture-popup" or
            window["url"] != "about:blank" or not {"width=128", "height=100"} <= set(window["windowFeatures"]) or
            prerender["key"]["action"] != "Prerender" or not prerender["key"]["url"].endswith("/prerender") or
            prerender["status"] != "Failure" or prerender["prerenderStatus"] != "PreloadingDisabled" or
            distributed["nodeName"] != "B" or distributed["backendNodeId"] <= 0 or
            bodies["DOM.affectedByStartingStylesFlagUpdated"]["affectedByStartingStyles"] is not True or
            bodies["Network.resourceChangedPriority"]["timestamp"] <= 0):
        raise ValueError("Dialog, window, prerender or style event")
    player = bodies["Media.playerCreated"]["player"]["playerId"]
    for event, field in (("ErrorsRaised", "errors"), ("EventsAdded", "events"),
                         ("MessagesLogged", "messages"), ("PropertiesChanged", "properties")):
        report = bodies["Media.player" + event]
        if report["playerId"] != player or not report[field]:
            raise ValueError("Media player report")
    attached = bodies["Target.attachedToTarget"]
    worker = attached["targetInfo"]["targetId"]
    detached = bodies["Target.detachedFromTarget"]
    message = bodies["Target.receivedMessageFromTarget"]
    changed = bodies["Target.targetInfoChanged"]["targetInfo"]
    if (not worker or attached["targetInfo"]["type"] != "worker" or not changed["attached"] or
            changed["targetId"] != worker or bodies["Target.targetDestroyed"]["targetId"] != worker or
            message["sessionId"] != attached["sessionId"] or detached["sessionId"] != attached["sessionId"] or
            detached["targetId"] != worker or message["targetId"] != worker or
            json.loads(message["message"]) != {"method": "Inspector.workerScriptLoaded", "params": {}} or
            bodies["Page.documentOpened"]["frame"]["parentId"] != changed["parentId"]):
        raise ValueError("Worker lifecycle or child document")
    rule = bodies["Preload.ruleSetUpdated"]["ruleSet"]
    sources = bodies["Preload.preloadingAttemptSourcesUpdated"]
    attempt, = sources["preloadingAttemptSources"]
    prefetch = bodies["Preload.prefetchStatusUpdated"]
    if (rule["id"] != bodies["Preload.ruleSetRemoved"]["id"] or attempt["ruleSetIds"] != [rule["id"]] or
            sources["loaderId"] != rule["loaderId"] or attempt["key"] != prefetch["key"] or
            attempt["key"]["loaderId"] != rule["loaderId"] or attempt["key"]["action"] != "Prefetch" or
            not prefetch["prefetchUrl"].endswith("/prefetch-target") or prefetch["prefetchUrl"] != attempt["key"]["url"]):
        raise ValueError("Preload rule or prefetch identity")
    heap = bodies["HeapProfiler.reportHeapSnapshotProgress"]
    added = bodies["DOM.pseudoElementAdded"]
    removed = bodies["DOM.pseudoElementRemoved"]
    requested = bodies["Page.frameRequestedNavigation"]
    timeline = bodies["PerformanceTimeline.timelineEventAdded"]["event"]
    metrics = bodies["Performance.metrics"]
    if (heap["finished"] is not True or heap["done"] != heap["total"] or
            added["parentId"] != removed["parentId"] or added["pseudoElement"]["nodeId"] != removed["pseudoElementId"] or
            requested["frameId"] != bodies["Page.frameSubtreeWillBeDetached"]["frameId"] or
            requested["url"] != "data:text/html,<title>Child</title>" or
            bodies["Runtime.inspectRequested"]["object"]["className"] != "HTMLBodyElement" or
            bodies["Runtime.exceptionRevoked"]["reason"] != "Handler added to rejected promise" or
            timeline["type"] != "largest-contentful-paint" or timeline["time"] <= 0 or metrics["title"] != "fixture" or
            not any(m["name"] == "Timestamp" and m["value"] > 0 for m in metrics["metrics"])):
        raise ValueError("Page event payload")
    return values


def validate_events(records):
    if len(records) != len(LIVE_EVENTS) or {r["query"] for r in records} != LIVE_EVENTS:
        raise ValueError("Missing or duplicate live events")
    bodies = {r["query"]: json.loads(r["raw"]) for r in records}
    ad = bodies["DOM.adRelatedStateUpdated"]
    if type(ad["nodeId"]) is not int or ad["nodeId"] <= 0 or ad["adProvenance"] != {"filterlistRule": "ad-marker.svg$image"}:
        raise ValueError("Unexpected ad image node or filter rule")
    prompt = bodies["DeviceAccess.deviceRequestPrompted"]
    if not isinstance(prompt["id"], str) or not prompt["id"] or prompt["devices"] != []:
        raise ValueError("Unexpected Bluetooth device prompt")
    if bodies["Inspector.detached"] != {"reason": "Render process gone."}:
        raise ValueError("Unexpected inspector detach reason")
    cache = bodies["Page.compilationCacheProduced"]
    script = urlsplit(cache["url"])
    cache_data = b64decode(cache["data"], validate=True)
    if (script.scheme != "http" or script.hostname != "127.0.0.1" or not script.port or
            script.path != "/compile.js" or script.query or script.fragment or not cache_data):
        raise ValueError("Unexpected compilation cache")
    delta = bodies["Profiler.preciseCoverageDeltaUpdate"]
    coverage, = (entry for entry in delta["result"] if entry["url"] == f"http://127.0.0.1:{script.port}/coverage.html")
    function, = (fn for fn in coverage["functions"] if fn["functionName"] == "covered")
    if (delta["occasion"] != "DomContentLoaded" or not coverage["scriptId"] or
            function["ranges"] != [{"startOffset": 0, "endOffset": len("function covered(){return 11}"), "count": 1}]):
        raise ValueError("Unexpected precise coverage delta")
    if bodies["Network.deviceBoundSessionsAdded"] != {"sessions": []}:
        raise ValueError("Unexpected initial session snapshot")
    creation = bodies["Network.deviceBoundSessionEventOccurred"]
    if (not isinstance(creation["eventId"], str) or not creation["eventId"] or
            creation["site"] != "https://127.0.0.1" or creation["succeeded"] is not False or
            creation["creationEventDetails"] != {"fetchResult": "InvalidConfigJson"}):
        raise ValueError("Unexpected device-bound session creation result")
    dialog = bodies["FedCm.dialogShown"]
    account, = dialog["accounts"]
    provider = urlsplit(account["idpConfigUrl"])
    if (not dialog["dialogId"] or dialog["dialogType"] != "AccountChooser" or
            bodies["FedCm.dialogClosed"]["dialogId"] != dialog["dialogId"] or
            account["accountId"] != "test" or account["email"] != "test@example.test" or
            provider.scheme != "http" or provider.hostname != "localhost" or not provider.port or
            provider.path != "/config.json" or account["idpLoginUrl"] != f"http://localhost:{provider.port}/login"):
        raise ValueError("FedCM account or dialog identity")
    parent = bodies["DOM.childNodeInserted"]["parentNodeId"]
    node = bodies["DOM.childNodeInserted"]["node"]
    removed = bodies["DOM.childNodeRemoved"]
    stylesheet = bodies["CSS.styleSheetAdded"]["header"]
    context = bodies["Runtime.executionContextCreated"]["context"]
    script = bodies["Debugger.scriptParsed"]
    frame = bodies["Page.frameNavigated"]["frame"]
    request = bodies["Network.requestWillBeSent"]
    finish = bodies["Network.loadingFinished"]
    binding = bodies["Runtime.bindingCalled"]
    console = bodies["Runtime.consoleAPICalled"]
    exception = bodies["Runtime.exceptionThrown"]
    paused = bodies["Debugger.paused"]
    child = bodies["Page.frameAttached"]
    detached = bodies["Page.frameDetached"]
    response = bodies["Network.responseReceived"]
    data = bodies["Network.dataReceived"]
    edited_text = bodies["DOM.characterDataModified"]
    removed_sheet = bodies["CSS.styleSheetRemoved"]["styleSheetId"]
    destroyed_context = bodies["Runtime.executionContextDestroyed"]
    lifecycle = bodies["Page.lifecycleEvent"]
    failed = bodies["Network.loadingFailed"]
    profile_started = bodies["Profiler.consoleProfileStarted"]
    profile_finished = bodies["Profiler.consoleProfileFinished"]
    profile = profile_finished["profile"]
    animation_id = bodies["Animation.animationCreated"]["id"]
    animation_started = bodies["Animation.animationStarted"]["animation"]
    animation_updated = bodies["Animation.animationUpdated"]["animation"]
    heap_chunk = bodies["HeapProfiler.addHeapSnapshotChunk"]["chunk"]
    heap_stats = bodies["HeapProfiler.heapStatsUpdate"]["statsUpdate"]
    heap_object = bodies["HeapProfiler.lastSeenObjectId"]
    payload = "cefsharp-event-payload"
    shadow = bodies["DOM.shadowRootPushed"]
    chooser = bodies["Page.fileChooserOpened"]
    if (shadow["hostId"] <= 0 or shadow["root"]["shadowRootType"] != "open" or shadow["root"]["nodeId"] <= 0 or
            chooser["frameId"] != frame["id"] or
            chooser["mode"] != "selectSingle" or chooser["backendNodeId"] <= 0):
        raise ValueError("Shadow root or file chooser event payload")
    if (parent <= 0 or node["nodeName"] != "SPAN" or node["nodeId"] <= 0 or
            removed["parentNodeId"] != parent or removed["nodeId"] != node["nodeId"] or
            edited_text != {"nodeId": node["children"][0]["nodeId"], "characterData": "updated text"} or
            bodies["DOM.attributeRemoved"] != {"nodeId": parent, "name": "data-fixture"} or
            bodies["DOM.documentUpdated"] != {} or
            stylesheet["origin"] != "inspector" or not stylesheet["styleSheetId"] or
            not removed_sheet or removed_sheet == stylesheet["styleSheetId"] or
            context["name"] != "cefsharp-event-world" or context["id"] <= 0 or
            destroyed_context["executionContextId"] <= 0 or destroyed_context["executionContextId"] == context["id"] or
            script["url"] != "cefsharp-live-events.js" or not script["scriptId"] or
            frame["url"] != EVENT_PAGE or frame["id"] != request["frameId"] or
            not 0 < bodies["Page.domContentEventFired"]["timestamp"] <= bodies["Page.loadEventFired"]["timestamp"] or
            request["request"]["url"] != EVENT_PAGE or
            request["requestId"] != finish["requestId"] or finish["timestamp"] <= 0 or
            binding != {"name": "cefsharpEventBinding", "payload": payload, "executionContextId": console["executionContextId"]} or
            console["executionContextId"] <= 0 or console["type"] != "log" or
            console["args"] != [{"type": "string", "value": payload}] or
            exception["exceptionDetails"]["exceptionId"] <= 0 or
            "cefsharp-event-exception" not in exception["exceptionDetails"]["exception"]["description"] or
            not paused["callFrames"] or bodies["Debugger.resumed"] != {} or
            profile_started["title"] != "cefsharp-console-profile" or profile_finished["title"] != profile_started["title"] or
            not profile_started["id"] or profile_finished["id"] != profile_started["id"] or
            not profile["nodes"] or profile["endTime"] <= profile["startTime"] or
            not animation_id or animation_started["id"] != animation_id or animation_updated["id"] != animation_id or
            animation_updated["source"]["duration"] != 1500 or bodies["Animation.animationCanceled"]["id"] != animation_id or
            not heap_chunk.startswith('{"snapshot":') or '"node_fields"' not in heap_chunk or
            not heap_stats or len(heap_stats) % 3 or any(value < 0 for value in heap_stats) or
            heap_object["lastSeenObjectId"] <= 0 or heap_object["timestamp"] <= 0 or
            child["parentFrameId"] != frame["id"] or not child["frameId"] or child["frameId"] == frame["id"] or
            detached != {"frameId": child["frameId"], "reason": "remove"} or
            bodies["Page.frameStartedLoading"]["frameId"] != frame["id"] or
            bodies["Page.frameStoppedLoading"]["frameId"] != frame["id"] or
            lifecycle["frameId"] != frame["id"] or lifecycle["loaderId"] != frame["loaderId"] or
            lifecycle["name"] != "load" or lifecycle["timestamp"] <= 0 or
            response["requestId"] != request["requestId"] or response["response"]["url"] != EVENT_PAGE or
            response["response"]["status"] != 200 or data["requestId"] != request["requestId"] or data["dataLength"] <= 0 or
            not failed["requestId"] or failed["requestId"] == request["requestId"] or failed["type"] != "Fetch" or
            failed["blockedReason"] != "inspector"):
        raise ValueError("Live event payload")
    values = {
        "DOM.attributeRemoved": str(parent), "DOM.childNodeInserted": str(node["nodeId"]),
        "DOM.childNodeRemoved": str(node["nodeId"]), "DOM.documentUpdated": "updated",
        "CSS.styleSheetAdded": stylesheet["styleSheetId"], "Runtime.executionContextCreated": str(context["id"]),
        "Debugger.scriptParsed": script["scriptId"], "Page.frameNavigated": frame["id"], "Page.loadEventFired": "load",
        "Network.requestWillBeSent": request["requestId"], "Network.loadingFinished": finish["requestId"],
        "Runtime.bindingCalled": str(binding["executionContextId"]),
        "Runtime.consoleAPICalled": str(console["executionContextId"]),
        "Runtime.exceptionThrown": str(exception["exceptionDetails"]["exceptionId"]),
        "Debugger.paused": paused["callFrames"][0]["callFrameId"], "Debugger.resumed": "resumed",
        "Page.frameAttached": child["frameId"], "Page.frameDetached": detached["frameId"],
        "Page.domContentEventFired": "ready", "Network.responseReceived": response["requestId"],
        "Network.dataReceived": data["requestId"],
        "DOM.characterDataModified": str(edited_text["nodeId"]), "CSS.styleSheetRemoved": removed_sheet,
        "Runtime.executionContextDestroyed": str(destroyed_context["executionContextId"]),
        "Page.frameStartedLoading": frame["id"], "Page.frameStoppedLoading": frame["id"],
        "Page.lifecycleEvent": frame["id"], "Network.loadingFailed": failed["requestId"],
        "Profiler.consoleProfileStarted": profile_started["id"], "Profiler.consoleProfileFinished": profile_finished["id"],
        "Animation.animationCreated": animation_id, "Animation.animationStarted": animation_id,
        "Animation.animationUpdated": animation_id, "Animation.animationCanceled": animation_id,
        "HeapProfiler.addHeapSnapshotChunk": sha256(heap_chunk.encode("utf-8")).hexdigest().upper(),
        "HeapProfiler.heapStatsUpdate": ",".join(map(str, heap_stats)),
        "HeapProfiler.lastSeenObjectId": str(heap_object["lastSeenObjectId"]),
        "Network.deviceBoundSessionsAdded": "0",
        "Network.deviceBoundSessionEventOccurred": creation["eventId"],
        "Profiler.preciseCoverageDeltaUpdate": coverage["scriptId"],
        "Inspector.detached": bodies["Inspector.detached"]["reason"],
        "DeviceAccess.deviceRequestPrompted": prompt["id"],
        "Page.compilationCacheProduced": sha256(cache_data).hexdigest().upper(),
        "FedCm.dialogShown": dialog["dialogId"], "FedCm.dialogClosed": dialog["dialogId"],
        "DOM.shadowRootPushed": str(shadow["root"]["nodeId"]),
        "Page.fileChooserOpened": str(chooser["backendNodeId"]),
        **loopback_event_values(bodies, frame["id"]),
        **audio_event_values(bodies),
        **page_event_values(bodies),
    }
    if any(r["typed"] != values[r["query"]] or not r["typed"] for r in records):
        raise ValueError("Typed and raw live event values differ")
    return records


def compare_events(left, right, declarations):
    events = {r["name"]: r for r in declarations if r["kind"] == "event"}
    methods = {r["windows"].get("implementation"): r for r in declarations if r["kind"] == "method"}
    links = []
    for i, (a, b) in enumerate(zip(validate_events(left), validate_events(right), strict=True)):
        name = a["type"] + "::" + a["Name"]
        row = events[name]
        if (any(a[k] != b[k] for k in ("query", "type", "Name", "token", "add", "remove")) or
                a["query"] != a["type"].split(".")[-2] + "." + a["Name"][0].lower() + a["Name"][1:] or
                row["behavior"] not in ("proxy only", "OffScreen protocol observed")):
            raise ValueError(name)
        for access in ("add", "remove"):
            method = methods["CefSharp.Core/" + a[access]]
            if (method["name"] != a["type"] + "::" + access + "_" + a["Name"] or
                    method["asset"] != row["asset"] or method["token"] not in row["accessors"]):
                raise ValueError(name)
        links.append(dict(query=a["query"], asset=row["asset"], token=row["token"], signature=row["signature"],
                          source=row["behavior"], record=i, name=name))
    return links


def validate(sample):
    node = sample["node"]
    records = sample["records"]
    if node <= 0 or node != sample["modified"] or node != sample["removed"]:
        raise ValueError("DOM event node mismatch")
    if (len(records) != 327 + len(RENDERING_CALLS) + len(BLUETOOTH_UNAVAILABLE) + len(CAPABILITY_CALLS) or
            not (RENDERING_CALLS | CAPABILITY_CALLS) <= {r["query"] for r in records} or
            len({r["Id"] for r in records}) != len(records) or
            len({r["Browser"] for r in records}) != 1 or len({r["query"] for r in records}) != len(records)):
        raise ValueError("Missing or duplicate protocol calls")
    streams = [json.loads(r["Json"])["stream"] for r in records if r["query"] in RECORDING_CALLS]
    if not isinstance(streams[0], str) or not streams[0] or streams[0] != streams[1]:
        raise ValueError("Screen recording stream identity")
    for r in records:
        query = r["query"]
        body = json.loads(r["Json"])
        if r["Id"] <= 0 or r["Browser"] <= 0 or not isinstance(body, dict):
            raise ValueError(query)
        if query in REJECTED:
            if r["Success"] or body.get("code") != REJECTED[query] or not body.get("message") or r["model"] or r["decoding"]:
                raise ValueError(query)
            domain, operation = query.split(".")
            if domain in ("SmartCardEmulation", "BluetoothEmulation"):
                name = operation[0].lower() + operation[1:]
                if body["message"] != f"'{domain}.{name}' wasn't found":
                    raise ValueError(query)
        elif query == "DOM.GetContentQuads":
            if not r["Success"] or r["decoding"] != "$.quads[0]" or r["model"] or len(body["quads"][0]) != 8:
                raise ValueError(query)
        elif not r["Success"] or r["decoding"] or not r["model"]:
            raise ValueError(query)
        expected = {
            **dict.fromkeys(RENDERING_CALLS, {}),
            **CAPABILITY_RESULTS,
            "Memory.GetDOMCountersForLeakDetection": LEAK_ERROR,
            "Memory.ForciblyPurgeJavaScriptMemory": {},
            "Network.EmulateNetworkConditionsByRule": {"ruleIds": []},
            "Overlay.GetGridHighlightObjectsForTest": {"highlights": {}},
            "Emulation.GetOverriddenSensorInformation": {"requestedSamplingFrequency": 0},
            "DOM.QuerySelector": {"nodeId": node}, "DOM.QuerySelectorAll": {"nodeIds": [node]},
            "DOM.GetAttributes": {"attributes": ["data-probe", "verified"]},
            "DOM.GetOuterHTML": {"outerHTML": "<main>test</main>"},
            "DOM.GetSearchResults": {"nodeIds": [node]},
            "CSS.CollectClassNames": {"classNames": ["fixture"]},
            "CSS.GetStyleSheetText": {"text": ".fixture { color: rgb(120, 30, 20); }"},
            "CSS.ResolveValues": {"results": ["42px"]},
            "Network.FetchSchemefulSite": {"schemefulSite": "https://example.invalid"},
            "CSS.GetLonghandProperties": {"longhandProperties": [
                {"name": "margin-" + side, "value": value}
                for side, value in zip(("top", "right", "bottom", "left"), ("1px", "2px", "1px", "2px"), strict=True)
            ]},
            "Runtime.Evaluate": {"result": {"type": "string", "value": "test"}},
            "Runtime.CallFunctionOn": {"result": {"type": "number", "value": 42, "description": "42"}},
        }
        if query == "DOM.GetNodeForLocation" and body.get("nodeId") != node:
            raise ValueError(query)
        if query == "Page.AddScriptToEvaluateOnNewDocument" and not body.get("identifier"):
            raise ValueError(query)
        if query == "Page.CreateIsolatedWorld" and body["executionContextId"] <= 0:
            raise ValueError(query)
        if query == "Runtime.GetProperties" and [(p["name"], p["value"]["value"]) for p in body["result"]] != [("answer", 42)]:
            raise ValueError(query)
        if query in expected and body != expected[query]:
            raise ValueError(query)
    if not (REJECTED.keys() | {"DOM.GetContentQuads"}) <= {r["query"] for r in records}:
        raise ValueError("Missing error path")
    return records


def validate_storage(records):
    loads = [r for r in records if r["query"] == "Network.LoadNetworkResource"]
    if (len(loads) != 2 or len({r["token"] for r in loads}) != 2 or
            len(records) != len(STORAGE_CALLS) + 1 or {r["query"] for r in records} != STORAGE_CALLS or
            len({r["Id"] for r in records}) != len(records) or len({r["Browser"] for r in records}) != 1):
        raise ValueError("Missing or duplicate storage calls")
    bodies = {}
    for record in records:
        query = record["query"]
        body = json.loads(record["Json"])
        expected = {
            "DOMStorage.GetDOMStorageItems": (True, "$.entries[0]", False),
            "Memory.PrepareForLeakDetection": (False, None, False),
            "WebAuthn.AddCredential": (False, None, False),
        }.get(query, (True, None, True))
        if (record["Id"] <= 0 or record["Browser"] <= 0 or not isinstance(body, dict) or
                (record["Success"], record["decoding"], bool(record["model"])) != expected or
                query == "Memory.PrepareForLeakDetection" and body != LEAK_ERROR):
            raise ValueError(query)
        bodies[query] = body
    resources = [json.loads(r["Json"])["resource"] for r in loads]
    if (len({r["stream"] for r in resources}) != 2 or
            any(not r["stream"] or r["success"] is not True or r["httpStatusCode"] != 200 or
                r["headers"]["X-Fixture-Path"] != "/payload" or r["headers"]["Content-Length"] != "16" for r in resources) or
            bodies["FileSystem.GetDirectory"]["directory"] != {"name": "", "nestedDirectories": ["sample"], "nestedFiles": []}):
        raise ValueError("Loopback resource or origin private directory")
    original, = bodies["WebAuthn.GetCredentials"]["credentials"]
    changed = bodies["WebAuthn.GetCredential"]["credential"]
    rejection = bodies["WebAuthn.AddCredential"]
    if (not bodies["WebAuthn.AddVirtualAuthenticator"]["authenticatorId"] or rejection["code"] != -32602 or
            rejection["message"] != "Invalid parameters" or
            not rejection["data"].startswith("Failed to deserialize params.credential.credentialId - BINDINGS: binary value expected") or
            validate_credential(original, 1) != validate_credential(changed, 4) or
            original["backupEligibility"] or original["backupState"] or not changed["backupEligibility"] or not changed["backupState"]):
        raise ValueError("Virtual authenticator commands")
    dump = bodies["Tracing.RequestMemoryDump"]
    if dump["success"] is not True or int(dump["dumpGuid"], 16) <= 0:
        raise ValueError("Tracing memory dump")
    if (any(bodies[q] != {} for q in STORAGE_UPDATES) or
            b64decode(bodies["CacheStorage.RequestCachedResponse"]["response"]["body"], validate=True) != b"cache fixture"):
        raise ValueError("Storage tracking or cached response")
    database = bodies["IndexedDB.RequestDatabase"]["databaseWithObjectStores"]
    entries = bodies["IndexedDB.RequestData"]["objectStoreDataEntries"]
    cache, = bodies["CacheStorage.RequestCacheNames"]["caches"]

    def text(query, key):
        raw = bodies[query]
        return b64decode(raw[key], validate=True).decode("utf-8") if raw.get("base64Encoded") else raw[key]

    navigation = bodies["Page.Navigate"]
    if (not navigation["frameId"] or not navigation["loaderId"] or "errorText" in navigation or
            bodies["Page.GetResourceContent"] != {"content": "main { color: rgb(17, 34, 51); }\n", "base64Encoded": False} or
            bodies["Page.SearchInResource"] != {"result": [{"lineNumber": 0, "lineContent": "main { color: rgb(17, 34, 51); }"}]} or
            any(bodies[query] for query in (
                "Page.NavigateToHistoryEntry", "Page.Reload", "Page.SetDocumentContent",
                "Storage.ClearDataForStorageKey", "Storage.OverrideQuotaForOrigin"))):
        raise ValueError("Loopback navigation and storage response values")
    if (bodies["Network.GetRequestPostData"]["postData"] != "fixture-request" or
            bodies["Network.GetResponseBody"] != {"body": "fixture-response", "base64Encoded": False} or
            bodies["Network.SearchInResponseBody"]["result"] != [{"lineContent": "fixture-response", "lineNumber": 0}] or
            bodies["Network.SetCookie"] != {"success": True} or
            bodies["DOMStorage.GetDOMStorageItems"] != {"entries": [["flag", "fixture"]]} or
            bodies["IndexedDB.RequestDatabaseNames"]["databaseNames"] != ["cefsharp-fixture"] or
            database["name"] != "cefsharp-fixture" or [store["name"] for store in database["objectStores"]] != ["records"] or
            bodies["IndexedDB.GetMetadata"]["entriesCount"] != 2 or
            [(r["key"]["value"], r["value"]["value"]) for r in entries] != [("key-one", "alpha"), ("key-two", "beta")] or
            cache["cacheName"] != "cefsharp-cache" or not cache["cacheId"] or
            bodies["CacheStorage.RequestEntries"] != {"cacheDataEntries": [], "returnCount": 0} or
            text("Fetch.GetResponseBody", "body") != "response fixture" or
            not bodies["Fetch.TakeResponseBodyAsStream"]["stream"] or text("IO.Read", "data") != "stream fixture"):
        raise ValueError("Storage response values")
    return records


def validate_document(records):
    if (len(records) != len(DOCUMENT_CALLS) or {r["query"] for r in records} != DOCUMENT_CALLS or
            len({r["Id"] for r in records}) != len(records) or len({r["Browser"] for r in records}) != 1):
        raise ValueError("Missing or duplicate document calls")
    bodies = {}
    for record in records:
        query = record["query"]
        body = json.loads(record["Json"])
        model = ("$.documents[0].nodes.attributes[0]", False) if query == "DOMSnapshot.CaptureSnapshot" else (None, True)
        rejected = query == "CSS.SetNavigationText"
        if rejected:
            model = (None, False)
            if body != {"code": -32000, "message": "SyntaxError Selector or navigation rule text is not valid."}:
                raise ValueError(query)
        if (record["Id"] <= 0 or record["Browser"] <= 0 or record["Success"] == rejected or not isinstance(body, dict) or
                (record["decoding"], bool(record["model"])) != model):
            raise ValueError(query)
        bodies[query] = body
    for query, (field, text) in RULE_EDITS.items():
        if bodies[query][field]["text"] != text:
            raise ValueError(query)
    node = bodies["DOM.SetNodeName"]["nodeId"]
    if (any(bodies[q] != {} for q in GESTURES | {"Runtime.TerminateExecution", "Page.WaitForDebugger", "Page.Close"}) or
            bodies["DOM.PushNodeByPathToFrontend"] != {"nodeId": node} or
            bodies["DOM.GetElementByRelation"]["nodeId"] <= 0 or
            bodies["Debugger.Pause"] or bodies["DOM.SetTextMarker"] or bodies["CSS.ForcePositionTryOption"] or
            not bodies["Debugger.SetInstrumentationBreakpoint"]["breakpointId"].endswith(":beforeScriptExecution") or
            bodies["Emulation.SetVirtualTimePolicy"]["virtualTimeTicksBase"] <= 0):
        raise ValueError("DOM relationship, breakpoint or virtual time")
    snapshot = bodies["DOMSnapshot.CaptureSnapshot"]
    attributes = snapshot["documents"][0]["nodes"]["attributes"]
    input_file = bodies["DOM.GetFileInfo"]["path"].replace("\\", "/").rsplit("/", 1)[-1]
    styles = bodies["CSS.SetStyleTexts"]["styles"]
    location = bodies["CSS.GetLocationForSelector"]["ranges"]
    objects = bodies["Runtime.QueryObjects"]["objects"]
    breakpoint = bodies["Debugger.SetBreakpoint"]
    actual_location = breakpoint["actualLocation"]
    if (not breakpoint["breakpointId"] or actual_location["lineNumber"] != 2 or not actual_location["scriptId"] or
            actual_location not in [{k: v for k, v in row.items() if k != "type"}
                             for row in bodies["Debugger.GetPossibleBreakpoints"]["locations"]] or
            "return answer + 1;" not in bodies["Debugger.GetScriptSource"]["scriptSource"] or
            bodies["Debugger.SearchInContent"]["result"] != [{"lineNumber": 2, "lineContent": "  return answer + 1;"}] or
            bodies["Debugger.EvaluateOnCallFrame"]["result"]["value"] != 42 or bodies["Debugger.Resume"] != {}):
        raise ValueError("Debugger source, breakpoint or frame response")
    if any(bodies["DOMDebugger." + command] != {} for command in
           ("SetDOMBreakpoint", "RemoveDOMBreakpoint", "SetEventListenerBreakpoint", "RemoveEventListenerBreakpoint")):
        raise ValueError("DOM debugger response")
    if (node <= 0 or bodies["DOM.RequestNode"]["nodeId"] != node or
            bodies["DOM.PushNodesByBackendIdsToFrontend"]["nodeIds"] != [node] or
            bodies["DOM.GetFrameOwner"]["backendNodeId"] <= 0 or
            not input_file.startswith("cefsharp-document-") or not input_file.endswith(".txt") or
            bodies["CSS.AddRule"]["rule"]["selectorList"]["text"] != "#button" or
            len(styles) != 1 or "rgb(77, 88, 99)" not in styles[0]["cssText"] or
            location != [{"startLine": 0, "startColumn": 0, "endLine": 0, "endColumn": 7}] or
            bodies["CSS.SetRuleSelector"]["selectorList"]["text"] != "article#fixture" or
            node not in bodies["DOM.GetNodesForSubtreeByStyle"]["nodeIds"] or
            not attributes or not isinstance(attributes[0], list) or
            not {"ARTICLE", "rgb(31, 41, 59)"} <= set(snapshot["strings"]) or
            not bodies["Accessibility.GetChildAXNodes"]["nodes"] or
            bodies["DOMDebugger.GetEventListeners"]["listeners"][0]["type"] != "click" or
            objects["description"] != "Array(2)" or not objects["objectId"] or
            "runtime exception fixture" not in bodies["Runtime.GetExceptionDetails"]["exceptionDetails"]["text"] or
            bodies["Animation.GetCurrentTime"]["currentTime"] != 125 or
            not bodies["Animation.ResolveAnimation"]["remoteObject"]["objectId"] or
            int(bodies["HeapProfiler.GetHeapObjectId"]["heapSnapshotObjectId"]) <= 0 or
            not bodies["HeapProfiler.GetObjectByHeapObjectId"]["result"]["objectId"] or
            bodies["Runtime.AwaitPromise"]["result"]["value"] != 42):
        raise ValueError("Document response values")
    return records


def compare_records(left, right, declarations):
    methods = {r["windows"].get("implementation"): r for r in declarations if r["kind"] == "method"}
    links = []
    for a, b in zip(left, right, strict=True):
        query = a["query"]
        if any(a[k] != b[k] for k in ("query", "type", "Name", "token", "Success", "decoding", "model")):
            raise ValueError(query)
        first, second = json.loads(a["Json"]), json.loads(b["Json"])
        if (not a["Success"] and first != second) or first.keys() != second.keys():
            raise ValueError(query)
        row = methods["CefSharp.Core/" + a["token"]]
        domain, operation = query.split(".")
        if (row["name"] != a["type"] + "::" + a["Name"] or a["Name"] != operation + "Async" or
                domain != a["type"].split(".")[-2] or row["behavior"] not in ("proxy only", "OffScreen protocol observed")):
            raise ValueError(query)
        outcome = "rejected" if not a["Success"] else "decode error" if a["decoding"] else "returned"
        links.append(dict(query=query, asset=row["asset"], token=row["token"], signature=row["signature"],
                          source=row["behavior"], official=a["Id"], replacement=b["Id"], outcome=outcome))
    return links


def event_commands(events):
    event, = (r for r in events if r["query"] == "Target.targetCrashed")
    command = event["command"]
    if (command["query"] != "Page.Crash" or command["Id"] <= 0 or command["Browser"] <= 0 or
            command["Success"] or command["decoding"] or command["model"] or
            json.loads(command["Json"]) != {"code": -32000, "message": "Target crashed"}):
        raise ValueError("Renderer termination response")
    shown, = (r for r in events if r["query"] == "FedCm.dialogShown")
    opened, closed = shown["command"]
    if (opened["action"] != "OpenTabSearch" or closed["action"] != "CloseTabSearch" or
            not 0 < opened["Id"] < closed["Id"] or not 0 < opened["WindowId"] == closed["WindowId"] or
            not 0 < opened["Browser"] == closed["Browser"] or opened["token"] != closed["token"] or
            any(r["query"] != "Browser.ExecuteBrowserCommand" or not r["Success"] or r["decoding"] or
                r["model"] != "CefSharp.DevTools.DevToolsMethodResponse" or json.loads(r["Json"]) != {}
                for r in (opened, closed))):
        raise ValueError("Chrome window command response")
    return [command, opened]


def compare_commands(left, right, storage_left, storage_right, document_left, document_right,
                     event_left, event_right, declarations):
    baseline = compare_records(validate(left), validate(right), declarations)
    storage = compare_records(validate_storage(storage_left), validate_storage(storage_right), declarations)
    document = compare_records(validate_document(document_left), validate_document(document_right), declarations)
    recovery = compare_records(event_commands(event_left), event_commands(event_right), declarations)
    supported = {(r["asset"], r["token"]) for r in storage + document + recovery}
    if len(supported) != len(storage) + len(document) + len(recovery):
        raise ValueError("Overlapping storage and document calls")
    return [r for r in baseline if (r["asset"], r["token"]) not in supported] + storage + document + recovery


if __name__ == "__main__":
    folder, source = map(Path, sys.argv[1:])
    report = json.loads(source.read_bytes())
    files = [folder / f"{probe}-{side}.json" for probe in ("live", "live-storage", "live-document", "live-events")
             for side in ("official", "replacement")]
    links = compare_commands(*(json.loads(f.read_bytes()) for f in files), report["declarations"])
    digests = {f.name: sha256(f.read_bytes()).hexdigest() for f in [source, *files]}
    (folder / "live-links.json").write_text(json.dumps(dict(commit=report["commit"], inputs=digests,
                                                          links=links), indent=2), encoding="utf-8")
    print(len(links), "paired protocol calls")
    files = [folder / f"live-events-{side}.json" for side in ("official", "replacement")]
    events = compare_events(*(json.loads(f.read_bytes()) for f in files), report["declarations"])
    digests = {f.name: sha256(f.read_bytes()).hexdigest() for f in [source, *files]}
    (folder / "live-event-links.json").write_text(json.dumps(dict(commit=report["commit"], inputs=digests,
                                                                links=events), indent=2), encoding="utf-8")
    print(len(events), "paired protocol events")
