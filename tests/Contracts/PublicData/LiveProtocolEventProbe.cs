#if LIVE_PROTOCOL
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using CefSharp;
using CefSharp.Callback;
using CefSharp.OffScreen;

internal sealed class LiveProtocolEventProbe : IDevToolsMessageObserver
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> incoming = new();

    public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters)
    {
        if (!incoming.TryGetValue(method, out var messages)) return;
        using var reader = new StreamReader(parameters, leaveOpen: true);
        messages.Enqueue(reader.ReadToEnd());
    }

    public void OnDevToolsAgentAttached(IBrowser browser) { }
    public void OnDevToolsAgentDetached(IBrowser browser) { }
    public void OnDevToolsMethodResult(IBrowser browser, int id, bool success, Stream result) { }
    public bool OnDevToolsMessage(IBrowser browser, Stream data) => false;
    public void Dispose() { }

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
        using var view = new ChromiumWebBrowser("data:text/html,<title>Events</title><main></main>");
        if (!(await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success)
            throw new InvalidDataException("Initial navigation");
        var browser = view.GetBrowser();
        using var probe = new LiveProtocolEventProbe();
        using var registration = await Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().AddDevToolsMessageObserver(probe)).WaitAsync(Timeout);
        using var tools = browser.GetDevToolsClient();
        var watches = new List<(object Target, EventInfo Event, Delegate Handler, Func<Task<object>> Observe)>();
        Task<string> Watch<T>(object source, string domain, string name, Func<T, string?> typed, Func<JsonElement, string, bool> match)
        {
            string query = domain + "." + char.ToLowerInvariant(name[0]) + name[1..];
            var raw = new ConcurrentQueue<string>();
            if (!probe.incoming.TryAdd(query, raw)) throw new InvalidDataException(query);
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<T> listener = (_, e) =>
            {
                try
                {
                    var value = typed(e);
                    if (value != null) completion.TrySetResult(value);
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            };
            var evt = source.GetType().GetEvent(name) ?? throw new MissingMemberException(source.GetType().FullName, name);
            evt.AddEventHandler(source, listener);
            async Task<object> Result()
            {
                string typedValue;
                try { typedValue = await completion.Task.WaitAsync(Timeout); }
                catch (TimeoutException ex) { throw new TimeoutException(query + " typed delivery", ex); }
                foreach (string json in raw)
                {
                    using var body = JsonDocument.Parse(json);
                    if (!match(body.RootElement, typedValue)) continue;
                    return new
                    {
                        query, type = source.GetType().FullName, evt.Name,
                        token = $"0x{evt.MetadataToken:x8}",
                        add = $"0x{evt.AddMethod!.MetadataToken:x8}",
                        remove = $"0x{evt.RemoveMethod!.MetadataToken:x8}",
                        typed = typedValue, raw = json
                    };
                }
                throw new InvalidDataException(query + " raw delivery");
            }
            watches.Add((source, evt, listener, Result));
            return completion.Task;
        }
        static string? Read(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

        int node = 0, inserted = 0;
        const string script = "cefsharp-live-events.js";
        const string world = "cefsharp-event-world";
        const string binding = "cefsharpEventBinding";
        const string payload = "cefsharp-event-payload";
        const string exception = "cefsharp-event-exception";
        const string nextPage = "data:text/html,<title>Next</title><main>next-fixture</main>";
        const string childPage = "data:text/html,<title>Child</title>";
        int navigating = 0;
        int debugging = 0;
        var attribute = Watch<CefSharp.DevTools.DOM.AttributeRemovedEventArgs>(tools.DOM, "DOM", "AttributeRemoved",
            e => e.NodeId == node && e.Name == "data-fixture" ? e.NodeId.ToString() : null,
            (raw, value) => Read(raw, "nodeId") == value && Read(raw, "name") == "data-fixture");
        var child = Watch<CefSharp.DevTools.DOM.ChildNodeInsertedEventArgs>(tools.DOM, "DOM", "ChildNodeInserted",
            e => e.ParentNodeId == node && e.Node.NodeName == "SPAN" ? e.Node.NodeId.ToString() : null,
            (raw, value) => Read(raw, "parentNodeId") == node.ToString() && Read(raw.GetProperty("node"), "nodeId") == value);
        var removal = Watch<CefSharp.DevTools.DOM.ChildNodeRemovedEventArgs>(tools.DOM, "DOM", "ChildNodeRemoved",
            e => e.ParentNodeId == node && e.NodeId == inserted ? e.NodeId.ToString() : null,
            (raw, value) => Read(raw, "parentNodeId") == node.ToString() && Read(raw, "nodeId") == value);
        _ = Watch<EventArgs>(tools.DOM, "DOM", "DocumentUpdated", _ => Volatile.Read(ref navigating) == 1 ? "updated" : null,
            (raw, _) => raw.ValueKind == JsonValueKind.Object);
        _ = Watch<CefSharp.DevTools.CSS.StyleSheetAddedEventArgs>(tools.CSS, "CSS", "StyleSheetAdded",
            e => e.Header.Origin.ToString() == "Inspector" ? e.Header.StyleSheetId : null,
            (raw, value) => Read(raw.GetProperty("header"), "origin") == "inspector" && Read(raw.GetProperty("header"), "styleSheetId") == value);
        _ = Watch<CefSharp.DevTools.Runtime.ExecutionContextCreatedEventArgs>(tools.Runtime, "Runtime", "ExecutionContextCreated",
            e => e.Context.Name == world ? e.Context.Id.ToString() : null,
            (raw, value) => Read(raw.GetProperty("context"), "name") == world && Read(raw.GetProperty("context"), "id") == value);
        var called = Watch<CefSharp.DevTools.Runtime.BindingCalledEventArgs>(tools.Runtime, "Runtime", "BindingCalled",
            e => e.Name == binding && e.Payload == payload ? e.ExecutionContextId.ToString() : null,
            (raw, value) => Read(raw, "name") == binding && Read(raw, "payload") == payload && Read(raw, "executionContextId") == value);
        var console = Watch<CefSharp.DevTools.Runtime.ConsoleAPICalledEventArgs>(tools.Runtime, "Runtime", "ConsoleAPICalled",
            e => e.Args.Count == 1 && e.Args[0].Value?.ToString() == payload ? e.ExecutionContextId.ToString() : null,
            (raw, value) => Read(raw, "type") == "log" && Read(raw, "executionContextId") == value &&
                Read(raw.GetProperty("args")[0], "value") == payload);
        var thrown = Watch<CefSharp.DevTools.Runtime.ExceptionThrownEventArgs>(tools.Runtime, "Runtime", "ExceptionThrown",
            e => e.ExceptionDetails.Exception?.Description?.Contains(exception, StringComparison.Ordinal) == true
                ? e.ExceptionDetails.ExceptionId.ToString() : null,
            (raw, value) => Read(raw.GetProperty("exceptionDetails"), "exceptionId") == value &&
                Read(raw.GetProperty("exceptionDetails").GetProperty("exception"), "description")?.Contains(exception, StringComparison.Ordinal) == true);
        _ = Watch<CefSharp.DevTools.Debugger.ScriptParsedEventArgs>(tools.Debugger, "Debugger", "ScriptParsed",
            e => e.Url == script ? e.ScriptId : null,
            (raw, value) => Read(raw, "url") == script && Read(raw, "scriptId") == value);
        var paused = Watch<CefSharp.DevTools.Debugger.PausedEventArgs>(tools.Debugger, "Debugger", "Paused",
            e => Volatile.Read(ref debugging) == 1 && e.CallFrames.Count > 0 ? e.CallFrames[0].CallFrameId : null,
            (raw, value) => Read(raw.GetProperty("callFrames")[0], "callFrameId") == value);
        var resumed = Watch<EventArgs>(tools.Debugger, "Debugger", "Resumed",
            _ => paused.IsCompletedSuccessfully ? "resumed" : null,
            (raw, _) => raw.ValueKind == JsonValueKind.Object);
        string? mainFrame = null;
        var attached = Watch<CefSharp.DevTools.Page.FrameAttachedEventArgs>(tools.Page, "Page", "FrameAttached",
            e => e.ParentFrameId == mainFrame ? e.FrameId : null,
            (raw, value) => Read(raw, "parentFrameId") == mainFrame && Read(raw, "frameId") == value);
        var detached = Watch<CefSharp.DevTools.Page.FrameDetachedEventArgs>(tools.Page, "Page", "FrameDetached",
            e => attached.IsCompletedSuccessfully && e.FrameId == attached.Result ? e.FrameId : null,
            (raw, value) => Read(raw, "frameId") == value && Read(raw, "reason") == "remove");
        var childNavigation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Page.FrameNavigatedEventArgs> childLoaded = (_, e) =>
        {
            if (e.Frame.Url == childPage) childNavigation.TrySetResult(e.Frame.Id);
        };
        var navigation = Watch<CefSharp.DevTools.Page.FrameNavigatedEventArgs>(tools.Page, "Page", "FrameNavigated",
            e => e.Frame.Url == nextPage ? e.Frame.Id : null,
            (raw, value) => Read(raw.GetProperty("frame"), "url") == nextPage && Read(raw.GetProperty("frame"), "id") == value);
        _ = Watch<CefSharp.DevTools.Page.LoadEventFiredEventArgs>(tools.Page, "Page", "LoadEventFired",
            e => Volatile.Read(ref navigating) == 1 && e.Timestamp > 0 ? "load" : null,
            (raw, _) => raw.TryGetProperty("timestamp", out var timestamp) && timestamp.GetDouble() > 0);
        _ = Watch<CefSharp.DevTools.Page.DomContentEventFiredEventArgs>(tools.Page, "Page", "DomContentEventFired",
            e => Volatile.Read(ref navigating) == 1 && e.Timestamp > 0 ? "ready" : null,
            (raw, _) => raw.TryGetProperty("timestamp", out var timestamp) && timestamp.GetDouble() > 0);
        var requested = Watch<CefSharp.DevTools.Network.RequestWillBeSentEventArgs>(tools.Network, "Network", "RequestWillBeSent",
            e => e.Request.Url == nextPage ? e.RequestId : null,
            (raw, value) => Read(raw.GetProperty("request"), "url") == nextPage && Read(raw, "requestId") == value);
        _ = Watch<CefSharp.DevTools.Network.LoadingFinishedEventArgs>(tools.Network, "Network", "LoadingFinished",
            e => requested.IsCompletedSuccessfully && e.RequestId == requested.Result && e.Timestamp > 0 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && raw.GetProperty("timestamp").GetDouble() > 0);
        _ = Watch<CefSharp.DevTools.Network.ResponseReceivedEventArgs>(tools.Network, "Network", "ResponseReceived",
            e => e.Response.Url == nextPage && e.Response.Status == 200 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && Read(raw.GetProperty("response"), "url") == nextPage &&
                raw.GetProperty("response").GetProperty("status").GetInt32() == 200);
        _ = Watch<CefSharp.DevTools.Network.DataReceivedEventArgs>(tools.Network, "Network", "DataReceived",
            e => requested.IsCompletedSuccessfully && e.RequestId == requested.Result && e.DataLength > 0 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && raw.GetProperty("dataLength").GetInt32() > 0);

        tools.Page.FrameNavigated += childLoaded;
        try
        {
            await tools.DOM.EnableAsync().WaitAsync(Timeout);
            await tools.CSS.EnableAsync().WaitAsync(Timeout);
            await tools.Page.EnableAsync().WaitAsync(Timeout);
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
            await tools.Debugger.EnableAsync().WaitAsync(Timeout);
            await tools.Network.EnableAsync().WaitAsync(Timeout);
            await tools.Runtime.AddBindingAsync(binding).WaitAsync(Timeout);
            var evaluation = await view.EvaluateScriptAsync(
                $"{binding}('{payload}'); console.log('{payload}'); setTimeout(() => {{ throw new Error('{exception}'); }}, 0); true;").WaitAsync(Timeout);
            if (!evaluation.Success || evaluation.Result is not true) throw new InvalidDataException("Runtime events script");
            if (await called.WaitAsync(Timeout) != await console.WaitAsync(Timeout))
                throw new InvalidDataException("Runtime events context");
            await thrown.WaitAsync(Timeout);

            Volatile.Write(ref debugging, 1);
            var suspended = view.EvaluateScriptAsync("debugger; 42;");
            try { await paused.WaitAsync(Timeout); }
            finally { await tools.Debugger.ResumeAsync().WaitAsync(Timeout); }
            await resumed.WaitAsync(Timeout);
            var evaluated = await suspended.WaitAsync(Timeout);
            if (!evaluated.Success || Convert.ToInt32(evaluated.Result) != 42) throw new InvalidDataException("Resumed script");

            var document = (await tools.DOM.GetDocumentAsync(depth: -1).WaitAsync(Timeout)).Root;
            node = (await tools.DOM.QuerySelectorAsync(document.NodeId, "main").WaitAsync(Timeout)).NodeId;
            if (node <= 0) throw new InvalidDataException("Main node");
            await tools.DOM.RequestChildNodesAsync(node).WaitAsync(Timeout);
            await tools.DOM.SetAttributeValueAsync(node, "data-fixture", "value").WaitAsync(Timeout);
            await tools.DOM.RemoveAttributeAsync(node, "data-fixture").WaitAsync(Timeout);
            await attribute.WaitAsync(Timeout);
            var added = await view.EvaluateScriptAsync("document.querySelector('main').append(document.createElement('span')); true;").WaitAsync(Timeout);
            if (!added.Success || added.Result is not true) throw new InvalidDataException(added.Message);
            inserted = int.Parse(await child.WaitAsync(Timeout), System.Globalization.CultureInfo.InvariantCulture);
            await tools.DOM.RemoveNodeAsync(inserted).WaitAsync(Timeout);
            await removal.WaitAsync(Timeout);
            string frame = (await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout)).FrameTree.Frame.Id;
            mainFrame = frame;
            var addFrame = await view.EvaluateScriptAsync(
                $"const child = document.createElement('iframe'); child.id = 'child-fixture'; child.src = '{childPage}'; document.body.append(child); true;").WaitAsync(Timeout);
            if (!addFrame.Success || addFrame.Result is not true ||
                await childNavigation.Task.WaitAsync(Timeout) != await attached.WaitAsync(Timeout))
                throw new InvalidDataException("Child frame attached");
            var removeFrame = await view.EvaluateScriptAsync("document.querySelector('#child-fixture').remove(); true;").WaitAsync(Timeout);
            if (!removeFrame.Success || removeFrame.Result is not true) throw new InvalidDataException("Child frame removal");
            await detached.WaitAsync(Timeout);
            var cssId = (await tools.CSS.CreateStyleSheetAsync(frame).WaitAsync(Timeout)).StyleSheetId;
            await tools.CSS.SetStyleSheetTextAsync(cssId, "main { color: red; }").WaitAsync(Timeout);
            await tools.Page.CreateIsolatedWorldAsync(frame, world).WaitAsync(Timeout);
            var compiled = await tools.Runtime.CompileScriptAsync("42", script, true).WaitAsync(Timeout);
            if (string.IsNullOrEmpty(compiled.ScriptId)) throw new InvalidDataException("Compiled script");
            probe.incoming["DOM.documentUpdated"].Clear();
            probe.incoming["Page.loadEventFired"].Clear();
            probe.incoming["Page.domContentEventFired"].Clear();
            Volatile.Write(ref navigating, 1);
            view.LoadUrl(nextPage);
            if (await navigation.WaitAsync(Timeout) != frame) throw new InvalidDataException("Main frame navigation");
            return (await Task.WhenAll(watches.Select(w => w.Observe()))).ToList();
        }
        finally
        {
            tools.Page.FrameNavigated -= childLoaded;
            foreach (var watch in watches) watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
        }
    }
}
#endif
