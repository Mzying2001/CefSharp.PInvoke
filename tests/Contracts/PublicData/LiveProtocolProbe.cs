#if LIVE_PROTOCOL
using CefSharp;
using CefSharp.Callback;
using CefSharp.DevTools;
using CefSharp.OffScreen;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using Protocol = CefSharp.DevTools;
using Emulation = CefSharp.DevTools.Emulation;
using Overlay = CefSharp.DevTools.Overlay;
using Bluetooth = CefSharp.DevTools.BluetoothEmulation;
using SmartCard = CefSharp.DevTools.SmartCardEmulation;

internal sealed class LiveProtocolProbe : IDevToolsMessageObserver
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly Channel<(int Browser, int Id, bool Success, string Json)> replies =
        Channel.CreateUnbounded<(int, int, bool, string)>();

    public void OnDevToolsMethodResult(IBrowser browser, int id, bool success, Stream result)
    {
        using var reader = new StreamReader(result, leaveOpen: true);
        replies.Writer.TryWrite((browser.Identifier, id, success, reader.ReadToEnd()));
    }

    public void OnDevToolsAgentAttached(IBrowser browser) { }
    public void OnDevToolsAgentDetached(IBrowser browser) { }
    public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters) { }
    public bool OnDevToolsMessage(IBrowser browser, Stream data) => false;
    public void Dispose() { }

    internal Task<(int Browser, int Id, bool Success, string Json)> NextReplyAsync() =>
        replies.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

    public static void Run(string output)
    {
        try
        {
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
            if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
            object records;
            try { records = Observe().GetAwaiter().GetResult(); }
            finally
            {
                try { Cef.WaitForBrowsersToClose(10000); }
                finally { Cef.Shutdown(); }
            }
            File.WriteAllText(output, JsonSerializer.Serialize(records));
        }
        catch (Exception ex)
        {
            File.WriteAllText(output + ".error", ex.ToString());
            Environment.ExitCode = 1;
        }
    }

    private static async Task<object> Observe()
    {
        using var view = new ChromiumWebBrowser("data:text/html,<title>fixture</title><main>test</main>");
        await view.WaitForInitialLoadAsync().WaitAsync(Timeout);
        var browser = view.GetBrowser();
        using var probe = new LiveProtocolProbe();
        using var registration = await Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().AddDevToolsMessageObserver(probe));
        using var tools = browser.GetDevToolsClient();
        var records = new List<object>();
        var ids = new HashSet<int>();
        string[] queries =
        [
            "Runtime.GetIsolateId", "Runtime.GetHeapUsage", "Profiler.GetBestEffortCoverage", "HeapProfiler.GetSamplingProfile",
            "Tracing.GetCategories", "Tracing.GetTrackEventDescriptor", "Target.GetBrowserContexts", "Target.GetTargetInfo",
            "Target.GetTargets", "SystemInfo.GetInfo", "SystemInfo.GetProcessInfo", "Storage.GetCookies",
            "Storage.GetTrustTokens", "Performance.GetMetrics", "Page.GetAppManifest", "Page.GetInstallabilityErrors",
            "Page.GetAppId", "Page.GetFrameTree", "Page.GetLayoutMetrics", "Page.GetNavigationHistory", "Page.GetResourceTree",
            "Network.GetCookies", "Network.GetSecurityIsolationStatus", "Memory.GetDOMCounters",
            "Memory.GetAllTimeSamplingProfile", "Memory.GetBrowserSamplingProfile", "Memory.GetSamplingProfile",
            "Emulation.GetScreenInfos", "DOM.GetDocument", "DOM.GetTopLayerElements", "DOM.GetDetachedDomNodes",
            "CSS.GetEnvironmentVariables", "CSS.GetMediaQueries", "Browser.GetVersion", "Browser.GetWindowForTarget",
            "Browser.GetGlobalPrivacyControl", "Animation.GetPlaybackRate", "Accessibility.GetFullAXTree", "Accessibility.GetRootAXNode"
        ];
        string[] domains =
        [
            "Runtime", "Profiler", "HeapProfiler", "Debugger", "WebMCP", "WebAuthn", "WebAudio",
            "SmartCardEmulation", "ServiceWorker", "Security", "Preload", "Performance", "Page", "Network",
            "Media", "Log", "LayerTree", "Inspector", "IndexedDB", "FedCm", "DeviceAccess", "DOMStorage",
            "DOMSnapshot", "DOM", "Overlay", "CSS", "Autofill", "Audits", "Animation", "Accessibility"
        ];
        string[] isolated =
        [
            "DOM.QuerySelector", "DOM.QuerySelectorAll", "DOM.SetAttributeValue", "DOM.GetAttributes", "DOM.RemoveAttribute",
            "DOM.CollectClassNamesFromSubtree", "DOM.GetRelayoutBoundary", "DOM.RequestChildNodes", "DOM.GetNodeStackTraces",
            "DOM.SetInspectedNode", "DOM.GetContainerForNode", "DOM.GetQueryingDescendantsForContainer", "DOM.GetAnchorElement",
            "DOM.GetImplicitAnchorCandidates", "CSS.GetBackgroundColors", "CSS.GetComputedStyleForNode", "CSS.GetInlineStylesForNode",
            "CSS.GetAnimatedStylesForNode", "CSS.GetMatchedStylesForNode", "CSS.GetPlatformFontsForNode", "CSS.GetLayersForNode",
            "CSS.SetLocalFontsEnabled", "Runtime.Evaluate", "Runtime.SetCustomObjectFormatterEnabled", "Page.SetLifecycleEventsEnabled",
            "Emulation.SetFocusEmulationEnabled", "Emulation.SetEmitTouchEventsForMouse", "Emulation.SetTouchEmulationEnabled",
            "Network.SetAttachDebugStack", "Debugger.SetBreakpointsActive", "Overlay.GetHighlightObjectForTest",
            "Overlay.GetSourceOrderHighlightObjectForTest", "Overlay.SetShowDebugBorders", "Overlay.SetShowFPSCounter",
            "Overlay.SetShowScrollBottleneckRects", "Overlay.SetShowViewportSizeOnResize",
            "Page.GetSubApps", "Page.GetSiblingSubApps", "Page.GetAnnotatedPageContent",
            "Storage.GetPrivateVerificationTokens", "Storage.GetPrivateVerificationTokensIssuerConfigs",
            "DOM.GetBoxModel", "DOM.GetContentQuads", "DOM.GetOuterHTML", "DOM.DescribeNode", "DOM.ResolveNode",
            "DOM.ScrollIntoViewIfNeeded", "DOM.MarkUndoableState", "DOM.Undo", "DOM.Redo", "DOM.HideHighlight",
            "CSS.StartRuleUsageTracking", "CSS.TakeCoverageDelta", "CSS.StopRuleUsageTracking",
            "CSS.TakeComputedStyleUpdates", "Emulation.ClearDeviceMetricsOverride", "Emulation.ResetPageScaleFactor",
            "Emulation.SetEmulatedMedia", "Emulation.ClearIdleOverride", "Emulation.ClearDevicePostureOverride",
            "Emulation.ClearDisplayFeaturesOverride", "Emulation.ClearGeolocationOverride",
            "Accessibility.GetPartialAXTree", "Accessibility.GetAXNodeAndAncestors", "Accessibility.QueryAXTree",
            "FindInPage.FindNext", "FindInPage.FindPrev", "FindInPage.Stop",
            "EventBreakpoints.Disable", "DeviceOrientation.ClearDeviceOrientationOverride",
            "Runtime.DiscardConsoleEntries", "Runtime.GlobalLexicalScopeNames", "Runtime.RunIfWaitingForDebugger",
            "Profiler.Start", "Profiler.StartPreciseCoverage", "Profiler.TakePreciseCoverage", "Profiler.StopPreciseCoverage", "Profiler.Stop",
            "HeapProfiler.CollectGarbage", "HeapProfiler.StartSampling", "HeapProfiler.StopSampling",
            "Storage.GetStorageKey", "Storage.ClearCookies", "ServiceWorker.StopAllWorkers",
            "Page.BringToFront", "Page.CaptureScreenshot", "Page.CaptureSnapshot", "Page.PrintToPDF",
            "Page.ResetNavigationHistory", "Page.StopLoading", "Page.ClearCompilationCache",
            "Overlay.HideHighlight", "Overlay.SetPausedInDebuggerMessage", "Overlay.SetShowHinge",
            "Overlay.SetShowDisplayCutout", "Overlay.SetShowWindowControlsOverlay",
            "Network.ClearBrowserCache", "Network.ClearBrowserCookies", "Network.ConfigureDurableMessages", "Network.SetBlockedURLs",
            "Memory.StartSampling", "Memory.StopSampling", "Log.Clear", "Log.StopViolationsReport",
            "Input.CancelDragging", "Fetch.Enable", "Fetch.Disable", "FedCm.ResetCooldown", "Extensions.GetExtensions",
            "Emulation.SetAutoDarkModeOverride", "Emulation.SetDefaultBackgroundColorOverride",
            "Emulation.SetVirtualKeyboardGeometryOverride", "Emulation.SetEmulatedOSTextScale",
            "Emulation.SetGeolocationOverride", "Emulation.SetLocaleOverride", "Emulation.SetDataSaverOverride",
            "Emulation.SetCPUPerformanceOverride", "DOM.Focus", "DOM.HighlightNode", "DOM.ClearTextMarkers",
            "CrashReportContext.GetEntries", "Cast.Enable", "Cast.Disable", "CSS.TrackComputedStyleUpdatesForNode",
            "Browser.ResetPermissions", "Browser.GetBrowserCommandLine", "Browser.GetHistograms",
            "Ads.GetAdMetrics", "Ads.GetAdScripts",
            "Runtime.SetAsyncCallStackDepth", "Runtime.SetMaxCallStackSizeToCapture", "Runtime.AddBinding", "Runtime.RemoveBinding",
            "Debugger.SetAsyncCallStackDepth", "Debugger.SetSkipAllPauses",
            "Page.SetAdBlockingEnabled", "Page.SetBypassCSP", "Page.SetInterceptFileChooserDialog", "Page.SetPrerenderingAllowed",
            "Page.AddScriptToEvaluateOnNewDocument", "Page.RemoveScriptToEvaluateOnNewDocument",
            "Overlay.SetShowAdHighlights", "Overlay.SetShowPaintRects", "Overlay.SetShowLayoutShiftRegions",
            "Network.SetBypassServiceWorker", "Network.SetCacheDisabled", "Network.SetUserAgentOverride",
            "Network.EnableReportingApi", "Network.EnableDeviceBoundSessions", "Network.FetchSchemefulSite",
            "Emulation.SetCPUThrottlingRate", "Emulation.SetScrollbarsHidden", "Emulation.SetDocumentCookieDisabled",
            "Emulation.SetIdleOverride", "Emulation.SetPageScaleFactor", "Emulation.SetTimezoneOverride",
            "Emulation.SetHardwareConcurrencyOverride", "Emulation.SetUserAgentOverride", "Emulation.SetAutomationOverride",
            "DOM.SetNodeStackTracesEnabled", "DOM.GetNodeForLocation",
            "CSS.GetLonghandProperties", "Animation.SetPlaybackRate",
            "IndexedDB.RequestDatabaseNames", "CacheStorage.RequestCacheNames", "Audits.CheckFormsIssues"
        ];
        string[] scenario =
        [
            "Runtime.CompileScript", "Runtime.RunScript", "Runtime.GetProperties", "Runtime.CallFunctionOn",
            "Runtime.ReleaseObject", "Runtime.ReleaseObjectGroup",
            "Debugger.SetBlackboxPatterns", "Debugger.SetPauseOnExceptions", "Debugger.SetBreakpointByUrl", "Debugger.RemoveBreakpoint",
            "CSS.CreateStyleSheet", "CSS.SetStyleSheetText", "CSS.GetStyleSheetText", "CSS.CollectClassNames",
            "CSS.ForcePseudoState", "CSS.ForceStartingStyle", "CSS.ResolveValues",
            "Page.CreateIsolatedWorld", "Page.GetPermissionsPolicyState", "Page.GetOriginTrials",
            "Page.GetSpellCheckCustomDictionary", "Page.SetInputVisualization", "Page.GenerateTestReport",
            "Network.SetExtraHTTPHeaders", "Network.SetCookieControls", "Network.OverrideNetworkState",
            "Network.GetCertificate", "Network.GetResponseBody",
            "Emulation.SetDisabledImageTypes", "Emulation.SetSmallViewportHeightDifferenceOverride",
            "Emulation.SetSafeAreaInsetsOverride", "Emulation.SetEmulatedVisionDeficiency",
            "Storage.GetUsageAndQuota", "Storage.TrackCacheStorageForOrigin", "Storage.TrackIndexedDBForOrigin",
            "Storage.UntrackCacheStorageForOrigin", "Storage.UntrackIndexedDBForOrigin", "Storage.SetPrivateVerificationTokensTracking",
            "Input.SetIgnoreInputEvents", "Input.InsertText", "Input.ImeSetComposition", "Input.SetInterceptDrags",
            "DOM.PerformSearch", "DOM.GetSearchResults", "DOM.DiscardSearchResults",
            "DOM.CopyTo", "DOM.MoveTo", "DOM.RemoveNode", "DOM.SetAttributesAsText", "DOM.SetOuterHTML"
        ];
        string[] rendering =
        [
            "FindInPage.FindFirst", "DeviceOrientation.SetDeviceOrientationOverride",
            "EventBreakpoints.SetInstrumentationBreakpoint", "EventBreakpoints.RemoveInstrumentationBreakpoint",
            "DOMDebugger.SetXHRBreakpoint", "DOMDebugger.RemoveXHRBreakpoint", "DOMDebugger.SetBreakOnCSPViolation",
            "Debugger.SetBlackboxExecutionContexts", "PerformanceTimeline.Enable", "Log.StartViolationsReport",
            "Security.SetIgnoreCertificateErrors", "Page.SetFontFamilies", "Page.SetFontSizes", "Page.SetWebLifecycleState",
            "Page.SetSPCTransactionMode", "Page.SetRPHRegistrationMode", "Page.ProduceCompilationCache",
            "Overlay.HighlightNode", "Overlay.HighlightQuad", "Overlay.HighlightRect", "Overlay.HighlightSourceOrder",
            "Overlay.SetInspectMode", "Overlay.SetShowGridOverlays", "Overlay.SetShowFlexOverlays",
            "Overlay.SetShowScrollSnapOverlays", "Overlay.SetShowContainerQueryOverlays",
            "Overlay.SetShowInspectedElementAnchor", "Overlay.SetShowIsolatedElements", "Overlay.GetGridHighlightObjectsForTest",
            "Network.EmulateNetworkConditionsByRule", "CSS.TrackComputedStyleUpdates", "DOM.ForceShowInterest",
            "BackgroundService.StartObserving", "BackgroundService.SetRecording", "BackgroundService.ClearEvents",
            "BackgroundService.StopObserving", "Emulation.SetDevicePostureOverride", "Emulation.SetDisplayFeaturesOverride",
            "Emulation.SetSensorOverrideEnabled", "Emulation.SetSensorOverrideReadings", "Emulation.GetOverriddenSensorInformation",
            "Emulation.SetPressureSourceOverrideEnabled", "Emulation.SetPressureStateOverride", "Emulation.SetScriptExecutionDisabled",
            "Memory.SetPressureNotificationsSuppressed", "Memory.SimulatePressureNotification"
        ];
        // Use only this isolated page, absent identifiers and reserved origins for capability checks.
        string[] capabilities =
        [
            "Storage.ClearTrustTokens", "Storage.ClearPrivateVerificationTokens",
            "Storage.DeletePrivateVerificationToken", "Storage.RunBounceTrackingMitigations",
            "Page.GetAdScriptAncestry", "Page.HandleJavaScriptDialog", "Page.StartScreenRecording",
            "Page.StopScreenRecording", "Page.AddCompilationCache", "Network.ReplayXHR",
            "Network.StreamResourceContent", "Network.DeleteDeviceBoundSession", "Audits.GetEncodedResponse",
            "WebAudio.GetRealtimeData", "WebMCP.InvokeTool", "WebMCP.CancelInvocation", "Tethering.Bind",
            "Tethering.Unbind", "Target.ActivateTarget", "Target.AttachToTarget", "Target.AttachToBrowserTarget",
            "Target.CloseTarget", "Target.ExposeDevToolsProtocol", "Target.CreateBrowserContext",
            "Target.DetachFromTarget", "Target.DisposeBrowserContext", "Target.SetAutoAttach",
            "Target.AutoAttachRelated", "Target.SetRemoteLocations", "Target.GetDevToolsTarget",
            "Target.OpenDevTools", "SystemInfo.GetFeatureState", "PWA.GetOsAppState", "PWA.Install",
            "PWA.Uninstall", "PWA.Launch", "PWA.LaunchFilesInApp", "PWA.OpenCurrentPageInApp",
            "PWA.ChangeAppUserSettings", "HeadlessExperimental.BeginFrame", "FedCm.SelectAccount",
            "FedCm.ClickDialogButton", "FedCm.OpenUrl", "FedCm.DismissDialog", "Extensions.TriggerAction",
            "Extensions.LoadUnpacked", "Extensions.Uninstall", "Extensions.GetStorageItems",
            "Extensions.RemoveStorageItems", "Extensions.ClearStorageItems", "Extensions.SetStorageItems",
            "DigitalCredentials.SetVirtualWalletBehavior", "DeviceAccess.SelectPrompt", "DeviceAccess.CancelPrompt",
            "Cast.SetSinkToUse", "Cast.StartDesktopMirroring", "Cast.StartTabMirroring", "Cast.StopCasting",
            "Browser.SetPermission", "Browser.SetDownloadBehavior", "Browser.CancelDownload",
            "Browser.AddMockCamera", "Browser.GetHistogram", "Browser.GetWindowBounds", "Browser.SetWindowBounds",
            "Browser.SetContentsSize", "Browser.SetDockTile",
            "Browser.AddPrivacySandboxEnrollmentOverride", "Browser.SetGlobalPrivacyControl", "Autofill.Trigger",
            "Autofill.SetAddresses", "Emulation.AddScreen", "Emulation.UpdateScreen", "Emulation.RemoveScreen",
            "Emulation.SetPrimaryScreen", "LayerTree.CompositingReasons", "LayerTree.LoadSnapshot",
            "LayerTree.MakeSnapshot", "LayerTree.ProfileSnapshot", "LayerTree.ReleaseSnapshot",
            "LayerTree.ReplaySnapshot", "LayerTree.SnapshotCommandLog", "Debugger.ContinueToLocation",
            "Debugger.DisassembleWasmModule", "Debugger.NextWasmDisassemblyChunk", "Debugger.GetStackTrace",
            "Debugger.RestartFrame", "Debugger.SetBlackboxedRanges", "Debugger.SetBreakpointOnFunctionCall",
            "Debugger.SetReturnValue", "Debugger.SetVariableValue", "Debugger.StepInto", "Debugger.StepOut",
            "Debugger.StepOver", "DOM.HighlightRect", "Target.CreateTarget", "Browser.CrashGpuProcess"
        ];
        static object? CapabilityArgument(ParameterInfo p, string query) => p.Name switch
        {
            "url" when query == "Target.CreateTarget" => "about:blank",
            "browserContextId" when query == "Target.CreateTarget" => "missing-fixture",
            "sessionId" when query == "Target.DetachFromTarget" => "fixture-session",
            "width" when query == "Browser.SetContentsSize" => 320,
            _ when p.IsOptional => p.DefaultValue,
            "url" or "manifestId" or "issuerOrigin" => "https://example.invalid/",
            "id" when query.StartsWith("Extensions.") => "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "targetId" or "browserContextId" or "frameId" or "invocationId" or "contextId" or "screenId" or
            "tokenId" or "requestId" or "toolName" or "layerId" or "snapshotId" or "dialogId" or "deviceId" or
            "id" or "sinkName" or "streamId" or "objectId" or "variableName" or "callFrameId" => "missing-fixture",
            "scriptId" => "999999",
            "port" => 0,
            "featureState" => "FixtureFeature",
            "path" => Path.Combine(AppContext.BaseDirectory, "missing-fixture-extension"),
            "guid" => "00000000-0000-4000-8000-000000000001",
            "name" => "CefSharp.Fixture.MissingHistogram",
            "permission" => new Protocol.Browser.PermissionDescriptor { Name = "geolocation" },
            "setting" => Protocol.Browser.PermissionSetting.Denied,
            "behavior" => Protocol.Browser.SetDownloadBehaviorBehavior.Deny,
            "bounds" => new Protocol.Browser.Bounds { Width = 320, Height = 200 },
            "windowId" or "fieldId" => -1,
            "width" => 800,
            "height" => 600,
            "left" or "top" or "accountIndex" or "scopeNumber" => 0,
            "gpc" or "autoAttach" or "waitForDebuggerOnStart" or "accept" => false,
            "key" => new Protocol.Network.DeviceBoundSessionKey { Site = "https://example.invalid", Id = "missing" },
            "action" => Protocol.DigitalCredentials.VirtualWalletAction.Clear,
            "input" or "values" => new Dictionary<string, object> { ["fixture"] = true },
            "files" or "keys" => new[] { "fixture.txt" },
            "data" => new byte[] { 0, 127, 255 },
            "location" => new Protocol.Debugger.Location { ScriptId = "999999", LineNumber = 0 },
            "stackTraceId" => new Protocol.Runtime.StackTraceId { Id = "999999" },
            "newValue" => new Protocol.Runtime.CallArgument { Value = 1 },
            "locations" or "addresses" or "positions" or "tiles" => Array.CreateInstance(p.ParameterType.GenericTypeArguments.Single(), 0),
            _ when p.ParameterType.IsEnum => Enum.GetValues(p.ParameterType).GetValue(0),
            _ => throw new InvalidDataException(query + " " + p.Name)
        };
        string[] bluetooth =
        [
            "BluetoothEmulation.Enable", "BluetoothEmulation.SetSimulatedCentralState",
            "BluetoothEmulation.SimulatePreconnectedPeripheral", "BluetoothEmulation.SimulateAdvertisement",
            "BluetoothEmulation.AddService", "BluetoothEmulation.AddCharacteristic", "BluetoothEmulation.AddDescriptor",
            "BluetoothEmulation.SimulateGATTOperationResponse", "BluetoothEmulation.SimulateCharacteristicOperationResponse",
            "BluetoothEmulation.SimulateDescriptorOperationResponse", "BluetoothEmulation.SimulateGATTDisconnection",
            "BluetoothEmulation.RemoveDescriptor", "BluetoothEmulation.RemoveCharacteristic",
            "BluetoothEmulation.RemoveService", "BluetoothEmulation.Disable"
        ];
        static object BluetoothArgument(ParameterInfo parameter)
        {
            const string address = "02:00:00:00:00:01";
            const string service = "0000180f-0000-1000-8000-00805f9b34fb";
            return parameter.Name switch
            {
                "state" => Bluetooth.CentralState.PoweredOn,
                "leSupported" => true,
                "address" => address,
                "name" => "Fixture battery",
                "knownServiceUuids" => new[] { service },
                "manufacturerData" => Array.Empty<Bluetooth.ManufacturerData>(),
                "entry" => new Bluetooth.ScanEntry
                {
                    DeviceAddress = address, Rssi = -45,
                    ScanRecord = new Bluetooth.ScanRecord { Name = "Fixture battery", Uuids = new[] { service } }
                },
                "type" when parameter.ParameterType == typeof(Bluetooth.GATTOperationType) => Bluetooth.GATTOperationType.Connection,
                "type" when parameter.ParameterType == typeof(Bluetooth.CharacteristicOperationType) => Bluetooth.CharacteristicOperationType.Read,
                "type" => Bluetooth.DescriptorOperationType.Read,
                "code" => 0,
                "data" => new byte[] { 75 },
                "serviceUuid" => service,
                "characteristicUuid" => "00002a19-0000-1000-8000-00805f9b34fb",
                "descriptorUuid" => "00002901-0000-1000-8000-00805f9b34fb",
                "properties" => new Bluetooth.CharacteristicProperties { Read = true },
                "serviceId" => "fixture-service",
                "characteristicId" => "fixture-characteristic",
                "descriptorId" => "fixture-descriptor",
                _ => throw new InvalidDataException(parameter.Name)
            };
        }
        string[] smartCard =
        [
            "SmartCardEmulation.ReportEstablishContextResult", "SmartCardEmulation.ReportReleaseContextResult",
            "SmartCardEmulation.ReportListReadersResult", "SmartCardEmulation.ReportGetStatusChangeResult",
            "SmartCardEmulation.ReportBeginTransactionResult", "SmartCardEmulation.ReportPlainResult",
            "SmartCardEmulation.ReportConnectResult", "SmartCardEmulation.ReportDataResult",
            "SmartCardEmulation.ReportStatusResult", "SmartCardEmulation.ReportError"
        ];
        static object CardArgument(ParameterInfo parameter) => parameter.Name switch
        {
            "requestId" => "fixture-request",
            "contextId" or "handle" => 1,
            "readers" => new[] { "Fixture reader" },
            "readerStates" => Array.Empty<SmartCard.ReaderStateOut>(),
            "readerName" => "Fixture reader",
            "activeProtocol" or "protocol" => SmartCard.Protocol.T1,
            "data" or "atr" => new byte[] { 0x3b, 0 },
            "state" => SmartCard.ConnectionState.Present,
            "resultCode" => SmartCard.ResultCode.NoReadersAvailable,
            _ => throw new InvalidDataException(parameter.Name)
        };
        int root = 0, node = 0, bodyNode = 0, copyNode = 0;
        string? script = null, frameId = null, compiled = null, objectId = null, breakpoint = null, styleSheet = null, search = null;
        const string group = "cefsharp-fixture";
        const string css = ".fixture { color: rgb(120, 30, 20); }";
        var modified = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var removed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        tools.DOM.AttributeModified += (_, args) =>
        {
            if (args.Name == "data-probe" && args.Value == "verified") modified.TrySetResult(args.NodeId);
        };
        tools.DOM.AttributeRemoved += (_, args) =>
        {
            if (args.Name == "data-probe") removed.TrySetResult(args.NodeId);
        };
        object? RenderArgument(ParameterInfo parameter, string query) => parameter.Name switch
        {
            "query" => "test",
            "eventName" => "scriptFirstStatement",
            "url" => "/fixture-xhr",
            "alpha" => 30d,
            "beta" => 15d,
            "gamma" => 5d,
            "uniqueIds" => Array.Empty<string>(),
            "violationTypes" => Array.Empty<Protocol.DOMDebugger.CSPViolationType>(),
            "eventTypes" => new[] { "layout-shift" },
            "config" => new[] { new Protocol.Log.ViolationSetting { Name = Protocol.Log.ViolationSettingName.LongTask, Threshold = 100 } },
            "fontFamilies" => new Protocol.Page.FontFamilies { Standard = "Arial" },
            "fontSizes" => new Protocol.Page.FontSizes { Standard = 16 },
            "state" when query == "Page.SetWebLifecycleState" => Protocol.Page.SetWebLifecycleStateState.Active,
            "mode" when query == "Page.SetSPCTransactionMode" => Protocol.Page.SetSPCTransactionModeMode.None,
            "mode" when query == "Page.SetRPHRegistrationMode" => Protocol.Page.SetRPHRegistrationModeMode.None,
            "scripts" => new[] { new Protocol.Page.CompilationCacheParams { Url = "https://example.invalid/fixture.js" } },
            "nodeId" => node,
            "nodeIds" => new[] { node },
            "highlightConfig" => new Overlay.HighlightConfig { ShowInfo = true },
            "quad" => new double[] { 0, 0, 32, 0, 32, 16, 0, 16 },
            "x" or "y" => 1,
            "width" or "height" => 16,
            "sourceOrderConfig" => new Overlay.SourceOrderConfig
            {
                ParentOutlineColor = new Protocol.DOM.RGBA { R = 255 }, ChildOutlineColor = new Protocol.DOM.RGBA { B = 255 }
            },
            "mode" => Overlay.InspectMode.None,
            "inspectedElementAnchorConfig" => new Overlay.InspectedElementAnchorConfig { NodeId = node },
            "gridNodeHighlightConfigs" or "flexNodeHighlightConfigs" or "scrollSnapHighlightConfigs" or
                "containerQueryHighlightConfigs" or "isolatedElementHighlightConfigs" or "matchedNetworkConditions" =>
                Array.CreateInstance(parameter.ParameterType.GenericTypeArguments.Single(), 0),
            "propertiesToTrack" => new[] { new Protocol.CSS.CSSComputedStyleProperty { Name = "display", Value = "block" } },
            "service" => Protocol.BackgroundService.ServiceName.BackgroundSync,
            "posture" => new Emulation.DevicePosture { Type = Emulation.DevicePostureType.Folded },
            "features" => new[] { new Emulation.DisplayFeature { Orientation = Emulation.DisplayFeatureOrientation.Vertical, Offset = 10, MaskLength = 2 } },
            "type" => Emulation.SensorType.Accelerometer,
            "reading" => new Emulation.SensorReading { Xyz = new Emulation.SensorReadingXYZ { X = 1, Y = 2, Z = 3 } },
            "source" => Emulation.PressureSource.Cpu,
            "state" => Emulation.PressureState.Fair,
            "enabled" => true,
            "ignore" or "value" or "enable" or "shouldRecord" or "suppressed" => false,
            "level" => Protocol.Memory.PressureLevel.Moderate,
            _ when parameter.IsOptional => parameter.DefaultValue,
            _ => throw new InvalidDataException(query + "." + parameter.Name)
        };
        foreach (var query in domains.Select(d => d + ".Enable").Concat(queries).Concat(isolated).Concat(rendering).Concat(scenario).Concat(bluetooth).Concat(smartCard).Concat(capabilities)
                     .Concat(domains.Reverse().Select(d => d + ".Disable"))
                     .Concat(new[] { "Memory.ForciblyPurgeJavaScriptMemory", "Memory.GetDOMCountersForLeakDetection", "Browser.Close" }))
        {
            // Verify the page before memory cleanup and the final browser shutdown request.
            if (query == "Memory.ForciblyPurgeJavaScriptMemory")
            {
                if (node <= 0 || await modified.Task.WaitAsync(Timeout) != node || await removed.Task.WaitAsync(Timeout) != node)
                    throw new InvalidDataException("DOM attribute events");
                var updated = await view.EvaluateScriptAsync("document.querySelector('main').textContent").WaitAsync(Timeout);
                if (!updated.Success || !Equals(updated.Result, "updated fixture"))
                    throw new InvalidDataException("DOM replacement: " + updated.Message);
            }
            if (query == "Browser.Close")
            {
                var loaded = await view.LoadUrlAsync("data:text/html,<title>closing</title>").WaitAsync(Timeout);
                if (!loaded.Success || !browser.IsValid ||
                    !Equals((await view.EvaluateScriptAsync("document.title").WaitAsync(Timeout)).Result, "closing"))
                    throw new InvalidDataException("Browser not active before close");
            }
            var parts = query.Split('.');
            var domain = tools.GetType().GetProperty(parts[0])!.GetValue(tools)!;
            var method = domain.GetType().GetMethod(parts[1] + "Async") ?? throw new InvalidDataException(query);
            object? Argument(ParameterInfo p) => p.Name switch
            {
                "nodeId" when query.StartsWith("DOM.QuerySelector", StringComparison.Ordinal) => root,
                "nodeId" when query is "DOM.MoveTo" or "DOM.RemoveNode" => copyNode,
                "nodeId" => node,
                "targetNodeId" => bodyNode,
                "searchId" => search,
                "query" => "main",
                "fromIndex" => 0,
                "toIndex" => 1,
                "text" when query == "DOM.SetAttributesAsText" => "data-extra=\"literal\"",
                "outerHTML" => "<main>updated fixture</main>",
                "frameId" when scenario.Contains(query) => frameId,
                "styleSheetId" => styleSheet,
                "text" when query == "CSS.SetStyleSheetText" => css,
                "forcedPseudoClasses" => new[] { "hover" },
                "forced" => false,
                "values" => new[] { "calc(20px + 22px)" },
                "propertyName" => "width",
                "worldName" => group,
                "message" when query == "Page.GenerateTestReport" => "Generated report for the isolated browser fixture",
                "patterns" when query == "Debugger.SetBlackboxPatterns" => new[] { "^fixture-blackbox" },
                "state" when query == "Debugger.SetPauseOnExceptions" => CefSharp.DevTools.Debugger.SetPauseOnExceptionsState.None,
                "lineNumber" => 0,
                "url" when query == "Debugger.SetBreakpointByUrl" => "cefsharp-fixture.js",
                "breakpointId" => breakpoint,
                "sourceURL" => "cefsharp-fixture.js",
                "persistScript" => true,
                "scriptId" => compiled,
                "objectId" => objectId,
                "objectGroup" => group,
                "ownProperties" => true,
                "returnByValue" when query == "Runtime.CallFunctionOn" => true,
                "functionDeclaration" => "function() { return this.answer; }",
                "enableThirdPartyCookieRestriction" or "offline" => false,
                "latency" => 0d,
                "downloadThroughput" or "uploadThroughput" => -1d,
                "headers" => new CefSharp.DevTools.Network.Headers { ["X-CefSharp-Fixture"] = "true" },
                "requestId" => "cefsharp-fixture-missing-request",
                "imageTypes" => Array.Empty<CefSharp.DevTools.Emulation.DisabledImageType>(),
                "difference" => 12,
                "insets" => new CefSharp.DevTools.Emulation.SafeAreaInsets { Top = 2, Right = 4, Bottom = 6, Left = 8 },
                "type" when query == "Emulation.SetEmulatedVisionDeficiency" => CefSharp.DevTools.Emulation.SetEmulatedVisionDeficiencyType.None,
                "ignore" or "clicks" => false,
                "text" when query is "Input.InsertText" or "Input.ImeSetComposition" => "fixture",
                "selectionStart" => 0,
                "selectionEnd" => 7,
                "maxDepth" => 0,
                "size" => 20,
                "source" when query.StartsWith("Page.", StringComparison.Ordinal) => "window.fixtureScript=1",
                "identifier" => script,
                "userAgent" => "CefSharpFixture/1",
                "origin" => "https://example.invalid/",
                "rate" or "pageScaleFactor" or "playbackRate" => 1d,
                "timezoneId" => "UTC",
                "hardwareConcurrency" => 2,
                "isScreenUnlocked" or "isUserActive" or "isAllowed" => true,
                "enable" when !p.IsOptional => false,
                "skip" or "result" or "bypass" or "cacheDisabled" or "hidden" or "disabled" => false,
                "x" => 10,
                "y" => 10,
                "shorthandName" => "margin",
                "value" when query == "CSS.GetLonghandProperties" => "1px 2px",
                "selector" => "main",
                "name" => "data-probe",
                "expression" when query == "Runtime.CompileScript" => "({answer: 42})",
                "expression" => "document.querySelector('main').textContent",
                "value" when query == "DOM.SetAttributeValue" => "verified",
                "enabled" or "active" or "show" when !p.IsOptional => false,
                _ when p.IsOptional => p.DefaultValue,
                _ => throw new InvalidDataException(query)
            };
            Func<ParameterInfo, object?> argument = smartCard.Contains(query) ? CardArgument :
                capabilities.Contains(query) ? p => CapabilityArgument(p, query) :
                bluetooth.Contains(query) ? BluetoothArgument :
                rendering.Contains(query) ? p => RenderArgument(p, query) : Argument;
            var args = method.GetParameters().Select(argument).ToArray();
            var task = (Task)method.Invoke(domain, args)!;
            object? model = null;
            DevToolsClientException? failure = null;
            string? decoding = null;
            try
            {
                await task.WaitAsync(Timeout);
                model = task.GetType().GetProperty("Result")!.GetValue(task);
            }
            catch (TimeoutException ex) { throw new TimeoutException(query, ex); }
            catch (DevToolsClientException ex) { failure = ex; }
            catch (JsonException ex) when (query == "DOM.GetContentQuads" && ex.Path == "$.quads[0]") { decoding = ex.Path; }
            var raw = await probe.NextReplyAsync();
            if (model is DevToolsMethodResponse { Success: false } rejected)
            {
                if (rejected.MessageId != raw.Id || raw.Success) throw new InvalidDataException(query);
                model = null;
            }
            if (raw.Browser != browser.Identifier || raw.Id <= 0 || !ids.Add(raw.Id) || raw.Success != (model != null || decoding != null))
                throw new InvalidDataException(query);
            using var doc = JsonDocument.Parse(raw.Json);
            JsonElement Required(string key) => doc.RootElement.TryGetProperty(key, out var value) ? value :
                throw new InvalidDataException($"{query} response lacks {key}: {raw.Json}");
            if (decoding != null && doc.RootElement.GetProperty("quads")[0].GetArrayLength() != 8) throw new InvalidDataException(query);
            if (raw.Success && decoding == null && (model == null || model is DevToolsMethodResponse m && (!m.Success || m.MessageId != raw.Id)))
                throw new InvalidDataException(query + " response");
            if (failure != null && (failure.Response.MessageId != raw.Id || failure.Response.Code != doc.RootElement.GetProperty("code").GetInt32()))
                throw new InvalidDataException(query + " error");
            if (query == "Browser.CrashGpuProcess")
            {
                // Verify that this isolated view can repaint after the GPU process request.
                var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                view.Paint += (_, args) =>
                {
                    if (!args.IsPopup && args.Width == 512 && args.Height == 340)
                        painted.TrySetResult();
                };
                view.Size = new System.Drawing.Size(512, 340);
                await painted.Task.WaitAsync(Timeout);
            }
            if (query == "Page.AddScriptToEvaluateOnNewDocument")
                script = doc.RootElement.GetProperty("identifier").GetString();
            if (query == "DOM.GetDocument")
            {
                var rootNode = Required("root");
                root = rootNode.GetProperty("nodeId").GetInt32();
                bodyNode = rootNode.GetProperty("children").EnumerateArray().Single(n => n.GetProperty("nodeName").GetString() == "HTML")
                    .GetProperty("children").EnumerateArray().Single(n => n.GetProperty("nodeName").GetString() == "BODY").GetProperty("nodeId").GetInt32();
            }
            if (query == "DOM.QuerySelector") node = doc.RootElement.GetProperty("nodeId").GetInt32();
            if (query == "Page.GetFrameTree") frameId = Required("frameTree").GetProperty("frame").GetProperty("id").GetString();
            if (query == "Runtime.CompileScript") compiled = Required("scriptId").GetString();
            if (query == "Runtime.RunScript") objectId = Required("result").GetProperty("objectId").GetString();
            if (query == "Debugger.SetBreakpointByUrl") breakpoint = Required("breakpointId").GetString();
            if (query == "CSS.CreateStyleSheet") styleSheet = Required("styleSheetId").GetString();
            if (query == "DOM.PerformSearch") search = Required("searchId").GetString();
            if (query is "DOM.CopyTo" or "DOM.MoveTo") copyNode = Required("nodeId").GetInt32();
            if (query == "DOM.GetAttributes" && !doc.RootElement.GetProperty("attributes").EnumerateArray()
                .Select(x => x.GetString()).SequenceEqual(new[] { "data-probe", "verified" })) throw new InvalidDataException(query);
            if (query == "Runtime.Evaluate" && doc.RootElement.GetProperty("result").GetProperty("value").GetString() != "test")
                throw new InvalidDataException(query);
            records.Add(new { type = domain.GetType().FullName, method.Name, token = $"0x{method.MetadataToken:x8}",
                query, raw.Browser, raw.Id, raw.Success, decoding, model = model?.GetType().FullName, raw.Json });
        }
        if (!browser.IsValid || !view.CanExecuteJavascriptInMainFrame)
            throw new InvalidDataException("Embedded browser state after close acknowledgement");
        return new { records, node, modified = modified.Task.Result, removed = removed.Task.Result };
    }
}
#endif
