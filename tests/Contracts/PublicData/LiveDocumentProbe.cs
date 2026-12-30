#if LIVE_PROTOCOL
using System.Text.Json;
using CefSharp;
using CefSharp.DevTools;
using CefSharp.DevTools.CSS;
using CefSharp.DevTools.Input;
using CefSharp.OffScreen;
using DOM = CefSharp.DevTools.DOM;
using Debugger = CefSharp.DevTools.Debugger;

internal static class LiveDocumentProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Markup = """
        <!doctype html><title>Document fixture</title>
        <main id="fixture" style="color: black">before</main>
        <button id="button" style="position:absolute;left:20px;top:100px;width:100px;height:40px">click</button>
        <input id="entry" style="position:absolute;left:20px;top:160px">
        <input id="file" type="file"><div id="popover" popover>popover</div>
        <iframe id="child" srcdoc="<p>subframe</p>"></iframe>
        <script>
        window.clicks = 0;
        document.querySelector('#button').addEventListener('click', () => window.clicks++);
        </script>
        """;

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        try { File.WriteAllText(output, JsonSerializer.Serialize(Observe().GetAwaiter().GetResult())); }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
    }

    private static async Task<List<object>> Observe()
    {
        using var view = new ChromiumWebBrowser("data:text/html," + Uri.EscapeDataString(Markup));
        if (!(await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success)
            throw new InvalidDataException("Document fixture did not load");
        var browser = view.GetBrowser();
        using var tools = browser.GetDevToolsClient();
        await tools.DOM.EnableAsync().WaitAsync(Timeout);
        await tools.CSS.EnableAsync().WaitAsync(Timeout);
        await tools.Accessibility.EnableAsync().WaitAsync(Timeout);
        var identifiers = new HashSet<int>();
        var records = new List<object>();

        async Task<JsonElement> Send(object client, string operation, params object?[] args)
        {
            var owner = client.GetType();
            string query = owner.FullName!.Split('.')[^2] + "." + operation;
            var method = owner.GetMethod(operation + "Async") ?? throw new MissingMethodException(owner.FullName, operation);
            var inputs = method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray();
            using var probe = new LiveProtocolProbe();
            using var registration = await Cef.UIThreadTaskFactory
                .StartNew(() => browser.GetHost().AddDevToolsMessageObserver(probe)).WaitAsync(Timeout);
            var request = (Task)method.Invoke(client, inputs)!;
            int? resumeId = null;
            if (query == "Page.WaitForDebugger")
            {
                var resume = await tools.Runtime.RunIfWaitingForDebuggerAsync().WaitAsync(Timeout);
                Require(resume.Success, "Resume waiting page");
                resumeId = resume.MessageId;
            }
            object? model = null;
            string? decoding = null;
            DevToolsClientException? rejected = null;
            try
            {
                await request.WaitAsync(Timeout);
                model = request.GetType().GetProperty("Result")!.GetValue(request);
            }
            catch (JsonException ex) when (query == "DOMSnapshot.CaptureSnapshot" && ex.Path == "$.documents[0].nodes.attributes[0]")
            {
                decoding = ex.Path;
            }
            catch (DevToolsClientException ex) when (query == "CSS.SetNavigationText") { rejected = ex; }
            catch (Exception ex) { throw new InvalidDataException(query, ex); }
            var raw = await probe.NextReplyAsync();
            if (resumeId.HasValue)
            {
                var other = await probe.NextReplyAsync();
                if (raw.Id == resumeId) (raw, other) = (other, raw);
                Require(other.Id == resumeId && other.Success && other.Browser == browser.Identifier, "Debugger resume response");
            }
            if (raw.Browser != browser.Identifier || raw.Id <= 0 || !identifiers.Add(raw.Id) ||
                raw.Success != (rejected == null) || rejected != null && rejected.Response.MessageId != raw.Id ||
                model == null && decoding == null && rejected == null ||
                model is DevToolsMethodResponse response && (!response.Success || response.MessageId != raw.Id))
                throw new InvalidDataException(query + " " + raw.Json);
            using var json = JsonDocument.Parse(raw.Json);
            if (rejected != null)
                Require(rejected.Response.Code == json.RootElement.GetProperty("code").GetInt32(), query);
            records.Add(new
            {
                type = owner.FullName, method.Name, token = $"0x{method.MetadataToken:x8}",
                query, raw.Browser, raw.Id, raw.Success, decoding, model = model?.GetType().FullName, raw.Json
            });
            return json.RootElement.Clone();
        }

        async Task ExpectScript(string expression, object expected)
        {
            var result = await view.EvaluateScriptAsync(expression).WaitAsync(Timeout);
            Require(result.Success && result.Result?.ToString() == expected.ToString(), $"Expected {expected}: {expression}");
        }

        var document = (await tools.DOM.GetDocumentAsync(depth: -1).WaitAsync(Timeout)).Root;
        async Task<int> Find(string selector) =>
            (await tools.DOM.QuerySelectorAsync(document.NodeId, selector).WaitAsync(Timeout)).NodeId;
        async Task<string> EvaluateObject(string expression) =>
            (await tools.Runtime.EvaluateAsync(expression).WaitAsync(Timeout)).Result.ObjectId
            ?? throw new InvalidDataException("Missing remote object: " + expression);

        int fixture = await Find("#fixture");
        var renamed = await Send(tools.DOM, "SetNodeName", fixture, "article");
        fixture = renamed.GetProperty("nodeId").GetInt32();
        Require(fixture == await Find("article#fixture"), "Renamed DOM element");
        var described = (await tools.DOM.DescribeNodeAsync(nodeId: fixture, depth: 1).WaitAsync(Timeout)).Node;
        await Send(tools.DOM, "SetNodeValue", described.Children.Single().NodeId, "after");
        await ExpectScript("document.querySelector('article#fixture').textContent", "after");
        var pushed = await Send(tools.DOM, "PushNodesByBackendIdsToFrontend", new[] { described.BackendNodeId });
        Require(pushed.GetProperty("nodeIds")[0].GetInt32() == fixture, "Pushed node ID");
        var requested = await Send(tools.DOM, "RequestNode", await EvaluateObject("document.querySelector('#fixture')"));
        Require(requested.GetProperty("nodeId").GetInt32() == fixture, "Requested node ID");

        var tree = (await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout)).FrameTree;
        var child = (await Send(tools.DOM, "GetFrameOwner", tree.ChildFrames.Single().Frame.Id)).GetProperty("backendNodeId").GetInt32();
        var childNode = (await tools.DOM.DescribeNodeAsync(backendNodeId: child).WaitAsync(Timeout)).Node;
        Require(childNode.NodeName == "IFRAME", "Frame owner");

        int popover = await Find("#popover");
        await ExpectScript("document.querySelector('#button').popoverTargetElement = document.querySelector('#popover'); true", true);
        var related = await Send(tools.DOM, "GetElementByRelation", await Find("#button"), DOM.GetElementByRelationRelation.PopoverTarget);
        Require(related.GetProperty("nodeId").GetInt32() == popover, "Popover target node");
        await ExpectScript("document.querySelector('#button').removeAttribute('popovertarget'); true", true);
        var pathNode = await Send(tools.DOM, "PushNodeByPathToFrontend", "1,HTML,1,BODY,0,ARTICLE");
        Require(pathNode.GetProperty("nodeId").GetInt32() == fixture, "DOM path to article");
        await Send(tools.DOM, "SetTextMarker", DOM.SetTextMarkerType.Spelling, 0, 2, fixture);
        await Send(tools.CSS, "ForcePositionTryOption", fixture);
        await Send(tools.DOM, "ForceShowPopover", popover, true);
        await ExpectScript("document.querySelector('#popover').matches(':popover-open')", true);
        await tools.DOM.ForceShowPopoverAsync(popover, false).WaitAsync(Timeout);
        await ExpectScript("document.querySelector('#popover').matches(':popover-open')", false);

        string file = Path.Combine(Path.GetTempPath(), "cefsharp-document-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(file, "fixture-file").WaitAsync(Timeout);
        try
        {
            await Send(tools.DOM, "SetFileInputFiles", new[] { file }, await Find("#file"));
            await ExpectScript("document.querySelector('#file').files[0].name", Path.GetFileName(file));
            var fileInfo = await Send(tools.DOM, "GetFileInfo", await EvaluateObject("document.querySelector('#file').files[0]"));
            Require(fileInfo.GetProperty("path").GetString() == file, "File input path");
        }
        finally { File.Delete(file); }

        string sheet = (await tools.CSS.CreateStyleSheetAsync(tree.Frame.Id).WaitAsync(Timeout)).StyleSheetId;
        async Task EditRule(string operation, string source, string before, string after)
        {
            await tools.CSS.SetStyleSheetTextAsync(sheet, source).WaitAsync(Timeout);
            int column = source.IndexOf(before, StringComparison.Ordinal);
            var range = new SourceRange { StartLine = 0, EndLine = 0, StartColumn = column, EndColumn = column + before.Length };
            await Send(tools.CSS, operation, sheet, range, after);
            var updated = await tools.CSS.GetStyleSheetTextAsync(sheet).WaitAsync(Timeout);
            Require(updated.Text == source.Replace(before, after, StringComparison.Ordinal), operation);
        }
        await EditRule("SetMediaText", "@media screen { main { color: red; } }", "screen", "print");
        await EditRule("SetKeyframeKey", "@keyframes fixture { 10% { opacity: 0; } }", "10%", "20%");
        await EditRule("SetPropertyRulePropertyName", "@property --old { syntax: '*'; inherits: false; }", "--old", "--new");
        await EditRule("SetContainerQueryConditionText", "@container (width > 2px) { main { color: red; } }", "(width > 2px)", "(width > 3px)");
        await EditRule("SetSupportsText", "@supports (display: grid) { main { color: red; } }", "(display: grid)", "(display: flex)");
        const string navigationRule = "@navigation (at: --home) { main { color: red; } }";
        await tools.CSS.SetStyleSheetTextAsync(sheet, navigationRule).WaitAsync(Timeout);
        var invalid = await Send(tools.CSS, "SetNavigationText", sheet,
            new SourceRange { StartLine = 0, StartColumn = 12, EndLine = 0, EndColumn = 24 }, "(");
        Require(invalid.GetProperty("message").GetString() == "SyntaxError Selector or navigation rule text is not valid." &&
            (await tools.CSS.GetStyleSheetTextAsync(sheet).WaitAsync(Timeout)).Text == navigationRule, "Rejected navigation edit");
        await EditRule("SetScopeText", "@scope (main) { div { color: red; } }", "(main)", "(body)");
        await tools.CSS.SetStyleSheetTextAsync(sheet, "").WaitAsync(Timeout);
        var rule = await Send(tools.CSS, "AddRule", sheet, "#button { background-color: rgb(12, 34, 56); }",
            new SourceRange { StartLine = 0, StartColumn = 0, EndLine = 0, EndColumn = 0 });
        Require(rule.GetProperty("rule").GetProperty("selectorList").GetProperty("text").GetString() == "#button", "CSS rule");
        await ExpectScript("getComputedStyle(document.querySelector('#button')).backgroundColor", "rgb(12, 34, 56)");
        var declarationRange = rule.GetProperty("rule").GetProperty("style").GetProperty("range");
        SourceRange Range(JsonElement range) => new()
        {
            StartLine = range.GetProperty("startLine").GetInt32(), StartColumn = range.GetProperty("startColumn").GetInt32(),
            EndLine = range.GetProperty("endLine").GetInt32(), EndColumn = range.GetProperty("endColumn").GetInt32()
        };
        var styles = await Send(tools.CSS, "SetStyleTexts", new List<StyleDeclarationEdit>
        {
            new() { StyleSheetId = sheet, Range = Range(declarationRange), Text = " background-color: rgb(77, 88, 99); " }
        });
        Require(styles.GetProperty("styles").GetArrayLength() == 1, "Edited CSS declaration");
        await ExpectScript("getComputedStyle(document.querySelector('#button')).backgroundColor", "rgb(77, 88, 99)");
        var location = await Send(tools.CSS, "GetLocationForSelector", sheet, "#button");
        var ranges = location.GetProperty("ranges");
        Require(ranges.GetArrayLength() == 1, "CSS selector location");
        const string selector = "article#fixture";
        await Send(tools.CSS, "SetRuleSelector", sheet, Range(ranges[0]), selector);
        await ExpectScript($"getComputedStyle(document.querySelector('{selector}')).backgroundColor", "rgb(77, 88, 99)");
        await Send(tools.CSS, "SetEffectivePropertyValueForNode", fixture, "color", "rgb(31, 41, 59)");
        await ExpectScript("getComputedStyle(document.querySelector('#fixture')).color", "rgb(31, 41, 59)");
        var styled = await Send(tools.DOM, "GetNodesForSubtreeByStyle", document.NodeId,
            new List<CefSharp.DevTools.DOM.CSSComputedStyleProperty> { new() { Name = "color", Value = "rgb(31, 41, 59)" } });
        Require(styled.GetProperty("nodeIds").EnumerateArray().Any(node => node.GetInt32() == fixture), "Computed style node lookup");
        var snapshot = await Send(tools.DOMSnapshot, "CaptureSnapshot", (object)new[] { "color" });
        var strings = snapshot.GetProperty("strings").EnumerateArray().Select(s => s.GetString()).ToArray();
        Require(strings.Contains("ARTICLE") && strings.Contains("rgb(31, 41, 59)"), "DOM snapshot contents");

        var ax = (await tools.Accessibility.GetRootAXNodeAsync().WaitAsync(Timeout)).Node;
        var children = await Send(tools.Accessibility, "GetChildAXNodes", ax.NodeId);
        Require(children.GetProperty("nodes").GetArrayLength() > 0, "Accessibility children");
        var listeners = await Send(tools.DOMDebugger, "GetEventListeners", await EvaluateObject("document.querySelector('#button')"));
        Require(listeners.GetProperty("listeners")[0].GetProperty("type").GetString() == "click", "Event listener");
        var promise = await Send(tools.Runtime, "AwaitPromise", await EvaluateObject("Promise.resolve(42)"), true);
        Require(promise.GetProperty("result").GetProperty("value").GetInt32() == 42, "Resolved promise");
        string prototype = await EvaluateObject("globalThis.probeClass = class {}; globalThis.instances = [new probeClass(), new probeClass()]; probeClass.prototype");
        var objects = await Send(tools.Runtime, "QueryObjects", prototype);
        string objectId = objects.GetProperty("objects").GetProperty("objectId").GetString()!;
        var length = await tools.Runtime.CallFunctionOnAsync("function () { return this.length; }", objectId: objectId,
            returnByValue: true).WaitAsync(Timeout);
        Require(length.Result.Value?.ToString() == "2", "Object prototype lookup");
        const string exception = "runtime exception fixture";
        var evaluation = await tools.Runtime.EvaluateAsync($"throw new Error('{exception}')").WaitAsync(Timeout);
        var exceptionDetails = await Send(tools.Runtime, "GetExceptionDetails", evaluation.Result.ObjectId);
        Require(exceptionDetails.GetProperty("exceptionDetails").GetProperty("exception").GetProperty("description")
            .GetString()!.Contains(exception, StringComparison.Ordinal), "Runtime exception details");

        await Send(tools.Emulation, "SetDeviceMetricsOverride", 640, 480, 1.25d, false);
        await ExpectScript("[innerWidth,innerHeight,devicePixelRatio].join('/')", "640/480/1.25");
        await Send(tools.Input, "DispatchMouseEvent", DispatchMouseEventType.MousePressed, 30d, 115d,
            null, null, MouseButton.Left, 1, 1);
        await tools.Input.DispatchMouseEventAsync(DispatchMouseEventType.MouseReleased, 30, 115,
            button: MouseButton.Left, clickCount: 1).WaitAsync(Timeout);
        await ExpectScript("window.clicks", 1);
        await ExpectScript("document.querySelector('#entry').focus(); document.activeElement.id", "entry");
        await Send(tools.Input, "DispatchKeyEvent", DispatchKeyEventType.Char, null, null, "z");
        await ExpectScript("document.querySelector('#entry').value", "z");
        await tools.Emulation.SetTouchEmulationEnabledAsync(true, 1).WaitAsync(Timeout);
        await ExpectScript("""
            window.touches = [];
            const button = document.querySelector('#button');
            button.addEventListener('touchstart', e => touches.push(e.touches.length));
            button.addEventListener('touchend', e => touches.push(e.touches.length));
            true;
            """, true);
        await Send(tools.Input, "DispatchTouchEvent", DispatchTouchEventType.TouchStart, new List<TouchPoint> { new() { X = 30, Y = 115 } });
        await tools.Input.DispatchTouchEventAsync(DispatchTouchEventType.TouchEnd, []).WaitAsync(Timeout);
        await ExpectScript("touches.join('/')", "1/0");

        await tools.Profiler.EnableAsync().WaitAsync(Timeout);
        await Send(tools.Profiler, "SetSamplingInterval", 500);
        await tools.Profiler.StartAsync().WaitAsync(Timeout);
        await ExpectScript("const end = performance.now() + 30; while (performance.now() < end) {} true;", true);
        var profile = (await tools.Profiler.StopAsync().WaitAsync(Timeout)).Profile;
        Require(profile.EndTime > profile.StartTime && profile.Samples is { Length: > 0 }, "Sampling profile");

        await tools.Animation.EnableAsync().WaitAsync(Timeout);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Animation.AnimationStartedEventArgs> animationStarted = (_, e) =>
        {
            if (e.Animation.Source != null) started.TrySetResult(e.Animation.Id);
        };
        tools.Animation.AnimationStarted += animationStarted;
        try
        {
            await ExpectScript("""
                window.timeline = document.querySelector('#fixture').animate([{opacity: 0}, {opacity: 1}], {duration: 30000});
                true;
                """, true);
            string id = await started.Task.WaitAsync(Timeout);
            await Send(tools.Animation, "SetPaused", new[] { id }, true);
            await ExpectScript("timeline.playState", "paused");
            await Send(tools.Animation, "SeekAnimations", new[] { id }, 125d);
            var current = await Send(tools.Animation, "GetCurrentTime", id);
            Require(current.GetProperty("currentTime").GetDouble() == 125d, "Animation current time");
            await Send(tools.Animation, "SetTiming", id, 2500d, 50d);
            await ExpectScript("const timing = timeline.effect.getTiming(); [timing.duration, timing.delay].join('/')", "2500/50");
            var resolved = await Send(tools.Animation, "ResolveAnimation", id);
            string remote = resolved.GetProperty("remoteObject").GetProperty("objectId").GetString()!;
            var identity = await tools.Runtime.CallFunctionOnAsync("function () { return this === window.timeline; }",
                objectId: remote, returnByValue: true).WaitAsync(Timeout);
            Require(identity.Result.Value?.ToString() == "True", "Resolved animation object");
            await Send(tools.Animation, "ReleaseAnimations", (object)new[] { id });
            await ExpectScript("timeline.playState", "paused");
        }
        finally { tools.Animation.AnimationStarted -= animationStarted; }

        await tools.HeapProfiler.EnableAsync().WaitAsync(Timeout);
        await Send(tools.HeapProfiler, "StartTrackingHeapObjects", true);
        string retained = await EvaluateObject("globalThis.heapFixture = { answer: 42 }; heapFixture");
        await Send(tools.HeapProfiler, "TakeHeapSnapshot");
        var heap = await Send(tools.HeapProfiler, "GetHeapObjectId", retained);
        string heapId = heap.GetProperty("heapSnapshotObjectId").GetString()!;
        Require(int.TryParse(heapId, out int numeric) && numeric > 0, "Heap object identity");
        var addressed = await Send(tools.HeapProfiler, "GetObjectByHeapObjectId", heapId);
        string address = addressed.GetProperty("result").GetProperty("objectId").GetString()!;
        var readback = await tools.Runtime.CallFunctionOnAsync("function () { return this.answer; }",
            objectId: address, returnByValue: true).WaitAsync(Timeout);
        Require(readback.Result.Value?.ToString() == "42", "Heap object property");
        await Send(tools.HeapProfiler, "AddInspectedHeapObject", heapId);
        var inspected = await tools.Runtime.EvaluateAsync("$0 === heapFixture", includeCommandLineAPI: true, returnByValue: true).WaitAsync(Timeout);
        Require(inspected.Result.Value?.ToString() == "True", "Inspected heap object");
        await Send(tools.HeapProfiler, "StopTrackingHeapObjects");

        const string sourceUrl = "https://debugger.fixture.invalid/probe.js";
        const string source = "globalThis.debuggerFixture = function () {\n  const answer = 42;\n  return answer + 1;\n};\n//# sourceURL=" + sourceUrl;
        var parsed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var breakpointHit = new TaskCompletionSource<Debugger.PausedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<Debugger.ScriptParsedEventArgs> scriptParsed = (_, args) =>
        {
            if (args.Url == sourceUrl) parsed.TrySetResult(args.ScriptId);
        };
        EventHandler<Debugger.PausedEventArgs> paused = (_, args) => breakpointHit.TrySetResult(args);
        tools.Debugger.ScriptParsed += scriptParsed;
        tools.Debugger.Paused += paused;
        try
        {
            await tools.Debugger.EnableAsync().WaitAsync(Timeout);
            var installed = await tools.Runtime.EvaluateAsync(source).WaitAsync(Timeout);
            Require(installed.ExceptionDetails is null, "Debugger fixture script installation");
            string scriptId = await parsed.Task.WaitAsync(Timeout);
            var script = await Send(tools.Debugger, "GetScriptSource", scriptId);
            Require(script.GetProperty("scriptSource").GetString()!.StartsWith(source, StringComparison.Ordinal), "Debugger script source");
            var matches = await Send(tools.Debugger, "SearchInContent", scriptId, "return answer + 1");
            Require(matches.GetProperty("result")[0].GetProperty("lineNumber").GetDouble() == 2, "Debugger script search result");
            var returnLocation = new Debugger.Location { ScriptId = scriptId, LineNumber = 2 };
            var possible = await Send(tools.Debugger, "GetPossibleBreakpoints", returnLocation);
            Require(possible.GetProperty("locations").EnumerateArray().Any(item =>
                item.GetProperty("scriptId").GetString() == scriptId && item.GetProperty("lineNumber").GetInt32() == 2),
                "Debugger breakable source line");
            var breakpoint = await Send(tools.Debugger, "SetBreakpoint", returnLocation);
            string breakpointId = breakpoint.GetProperty("breakpointId").GetString()!;
            var execution = view.EvaluateScriptAsync("debuggerFixture()");
            var hit = await breakpointHit.Task.WaitAsync(Timeout);
            var frame = hit.CallFrames[0];
            Require(hit.HitBreakpoints.Contains(breakpointId) && frame.Location.ScriptId == scriptId && frame.Location.LineNumber == 2,
                "Debugger paused at the installed breakpoint");
            var local = await Send(tools.Debugger, "EvaluateOnCallFrame", frame.CallFrameId, "answer");
            Require(local.GetProperty("result").GetProperty("value").GetInt32() == 42, "Debugger frame local value");
            await Send(tools.Debugger, "Resume");
            var resumed = await execution.WaitAsync(Timeout);
            Require(resumed.Success && resumed.Result?.ToString() == "43", "Debugger resumed fixture result");
            await tools.Debugger.RemoveBreakpointAsync(breakpointId).WaitAsync(Timeout);

            var subtree = CefSharp.DevTools.DOMDebugger.DOMBreakpointType.SubtreeModified;
            await Send(tools.DOMDebugger, "SetDOMBreakpoint", fixture, subtree);
            breakpointHit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var mutation = view.EvaluateScriptAsync("document.querySelector('#fixture').append(' debugger'); true;");
            var domHit = await breakpointHit.Task.WaitAsync(Timeout);
            Require(domHit.Reason.ToString() == "DOM", "DOM mutation breakpoint reason");
            await tools.Debugger.ResumeAsync().WaitAsync(Timeout);
            Require((await mutation.WaitAsync(Timeout)).Success, "DOM mutation resumed");
            await Send(tools.DOMDebugger, "RemoveDOMBreakpoint", fixture, subtree);
            await ExpectScript("document.querySelector('#fixture').append(' removed'); document.querySelector('#fixture').textContent", "after debugger removed");

            await ExpectScript("window.clicks = 0", 0);
            await Send(tools.DOMDebugger, "SetEventListenerBreakpoint", "click");
            breakpointHit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var click = view.EvaluateScriptAsync("document.querySelector('#button').click(); window.clicks;");
            var listenerHit = await breakpointHit.Task.WaitAsync(Timeout);
            Require(listenerHit.Reason.ToString() == "EventListener", "Event listener breakpoint reason");
            await tools.Debugger.ResumeAsync().WaitAsync(Timeout);
            var delivered = await click.WaitAsync(Timeout);
            Require(delivered.Success && delivered.Result?.ToString() == "1", "Click listener resumed");
            await Send(tools.DOMDebugger, "RemoveEventListenerBreakpoint", "click");
            await ExpectScript("document.querySelector('#button').click(); window.clicks", 2);

            breakpointHit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Send(tools.Debugger, "Pause");
            var pendingScript = view.EvaluateScriptAsync("1 + 2");
            Require((await breakpointHit.Task.WaitAsync(Timeout)).CallFrames.Count > 0, "Paused script frame");
            await tools.Debugger.ResumeAsync().WaitAsync(Timeout);
            Require((await pendingScript.WaitAsync(Timeout)).Result?.ToString() == "3", "Manual pause resumed");

            breakpointHit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var instrumentation = await Send(tools.Debugger, "SetInstrumentationBreakpoint",
                Debugger.SetInstrumentationBreakpointInstrumentation.BeforeScriptExecution);
            var instrumented = view.EvaluateScriptAsync("2 + 3");
            var stopped = await breakpointHit.Task.WaitAsync(Timeout);
            Require(stopped.Reason.ToString() == "Instrumentation", "Script instrumentation pause");
            await tools.Debugger.RemoveBreakpointAsync(instrumentation.GetProperty("breakpointId").GetString()!).WaitAsync(Timeout);
            await tools.Debugger.ResumeAsync().WaitAsync(Timeout);
            Require((await instrumented.WaitAsync(Timeout)).Result?.ToString() == "5", "Instrumented script resumed");
        }
        finally
        {
            tools.Debugger.ScriptParsed -= scriptParsed;
            tools.Debugger.Paused -= paused;
            await tools.Debugger.DisableAsync().WaitAsync(Timeout);
        }
        // These gestures target only the private OffScreen view.
        await ExpectScript("""
            window.dragged = new Promise(resolve => document.addEventListener('dragenter', e => {
                e.preventDefault();
                resolve(e.dataTransfer.types.includes('text/plain'));
            }, {once:true}));
            true
            """, true);
        var drag = new CefSharp.DevTools.Input.DragData
        {
            Items = new[] { new DragDataItem { MimeType = "text/plain", Data = "fixture" } },
            DragOperationsMask = 1
        };
        await Send(tools.Input, "DispatchDragEvent", DispatchDragEventType.DragEnter, 30d, 115d, drag);
        await tools.Input.DispatchDragEventAsync(DispatchDragEventType.DragCancel, 30d, 115d, drag).WaitAsync(Timeout);
        Require((await view.EvaluateScriptAsPromiseAsync("return await window.dragged;").WaitAsync(Timeout)).Result is true,
            "Drag data delivered");
        await Send(tools.Input, "EmulateTouchFromMouseEvent", EmulateTouchFromMouseEventType.MousePressed, 30, 115, MouseButton.Left);
        await tools.Input.EmulateTouchFromMouseEventAsync(EmulateTouchFromMouseEventType.MouseReleased, 30, 115, MouseButton.Left)
            .WaitAsync(Timeout);
        await ExpectScript("window.clicks = 0", 0);
        await Send(tools.Input, "SynthesizeTapGesture", 30d, 115d, 60, 1, GestureSourceType.Mouse);
        await ExpectScript("window.clicks", 1);
        await ExpectScript("document.body.style.height='3000px'; window.scrollTo(0,0); true", true);
        await Send(tools.Input, "SynthesizeScrollGesture", 40d, 80d, 0d, -120d);
        await ExpectScript("window.scrollY > 0", true);
        await Send(tools.Input, "SynthesizePinchGesture", 40d, 80d, 1.1d);
        // No user script is running on this isolated target. Verify it still evaluates after both commands.
        await Send(tools.Runtime, "TerminateExecution");
        await Send(tools.Page, "WaitForDebugger");
        var elapsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tools.Emulation.VirtualTimeBudgetExpired += (_, _) => elapsed.TrySetResult();
        await ExpectScript("window.timerFired = false; setTimeout(() => timerFired = true, 500); true", true);
        await Send(tools.Emulation, "SetVirtualTimePolicy", CefSharp.DevTools.Emulation.VirtualTimePolicy.Advance, 1000d);
        await elapsed.Task.WaitAsync(Timeout);
        await ExpectScript("window.timerFired", true);
        await Send(tools.Page, "Close");
        using var closing = new CancellationTokenSource(Timeout);
        while (!browser.IsDisposed && browser.IsValid) await Task.Delay(20, closing.Token);
        return records;
    }

    private static void Require(bool valid, string stage)
    {
        if (!valid) throw new InvalidDataException(stage);
    }
}
#endif
