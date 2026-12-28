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
        const string nextPage = "data:text/html,<title>Next</title><main>next-fixture</main>";
        int navigating = 0;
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
        _ = Watch<CefSharp.DevTools.Debugger.ScriptParsedEventArgs>(tools.Debugger, "Debugger", "ScriptParsed",
            e => e.Url == script ? e.ScriptId : null,
            (raw, value) => Read(raw, "url") == script && Read(raw, "scriptId") == value);
        var navigation = Watch<CefSharp.DevTools.Page.FrameNavigatedEventArgs>(tools.Page, "Page", "FrameNavigated",
            e => e.Frame.Url == nextPage ? e.Frame.Id : null,
            (raw, value) => Read(raw.GetProperty("frame"), "url") == nextPage && Read(raw.GetProperty("frame"), "id") == value);
        _ = Watch<CefSharp.DevTools.Page.LoadEventFiredEventArgs>(tools.Page, "Page", "LoadEventFired",
            e => Volatile.Read(ref navigating) == 1 && e.Timestamp > 0 ? "load" : null,
            (raw, _) => raw.TryGetProperty("timestamp", out var timestamp) && timestamp.GetDouble() > 0);
        var requested = Watch<CefSharp.DevTools.Network.RequestWillBeSentEventArgs>(tools.Network, "Network", "RequestWillBeSent",
            e => e.Request.Url == nextPage ? e.RequestId : null,
            (raw, value) => Read(raw.GetProperty("request"), "url") == nextPage && Read(raw, "requestId") == value);
        _ = Watch<CefSharp.DevTools.Network.LoadingFinishedEventArgs>(tools.Network, "Network", "LoadingFinished",
            e => requested.IsCompletedSuccessfully && e.RequestId == requested.Result && e.Timestamp > 0 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && raw.GetProperty("timestamp").GetDouble() > 0);

        try
        {
            await tools.DOM.EnableAsync().WaitAsync(Timeout);
            await tools.CSS.EnableAsync().WaitAsync(Timeout);
            await tools.Page.EnableAsync().WaitAsync(Timeout);
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
            await tools.Debugger.EnableAsync().WaitAsync(Timeout);
            await tools.Network.EnableAsync().WaitAsync(Timeout);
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
            var cssId = (await tools.CSS.CreateStyleSheetAsync(frame).WaitAsync(Timeout)).StyleSheetId;
            await tools.CSS.SetStyleSheetTextAsync(cssId, "main { color: red; }").WaitAsync(Timeout);
            await tools.Page.CreateIsolatedWorldAsync(frame, world).WaitAsync(Timeout);
            var compiled = await tools.Runtime.CompileScriptAsync("42", script, true).WaitAsync(Timeout);
            if (string.IsNullOrEmpty(compiled.ScriptId)) throw new InvalidDataException("Compiled script");
            probe.incoming["DOM.documentUpdated"].Clear();
            probe.incoming["Page.loadEventFired"].Clear();
            Volatile.Write(ref navigating, 1);
            view.LoadUrl(nextPage);
            if (await navigation.WaitAsync(Timeout) != frame) throw new InvalidDataException("Main frame navigation");
            return (await Task.WhenAll(watches.Select(w => w.Observe()))).ToList();
        }
        finally
        {
            foreach (var watch in watches) watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
        }
    }
}
#endif
