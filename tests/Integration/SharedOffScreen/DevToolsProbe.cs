using CefSharp;
using CefSharp.Callback;
using CefSharp.DevTools;
using CefSharp.DevTools.Runtime;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class DevToolsProbe : IDevToolsMessageObserver
    {
        private const string Event = "Runtime.consoleAPICalled";
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
        private readonly TaskCompletionSource<int> detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int attachedId, attachCount, detachCount;
        private bool attached;
        private bool message;
        private bool observed;

        public bool OnDevToolsMessage(IBrowser browser, Stream data)
        {
            using var json = JsonDocument.Parse(data);
            if (json.RootElement.TryGetProperty("method", out var method) && method.GetString() == Event)
                message = Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
            return false;
        }

        public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters)
        {
            events.TryAdd(method, true);
            if (method != Event) { return; }
            using var json = JsonDocument.Parse(parameters);
            observed |= json.RootElement.GetProperty("args").EnumerateArray().Any(item =>
                item.TryGetProperty("value", out var value) && value.ToString() == "fixture-typed");
        }

        public void OnDevToolsAgentAttached(IBrowser browser)
        {
            attachCount++;
            attachedId = browser.Identifier;
            attached = Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
        }

        public void OnDevToolsAgentDetached(IBrowser browser)
        {
            detachCount++;
            detached.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) ? browser.Identifier : -1);
        }
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> events = new();
        private readonly System.Threading.Channels.Channel<(int Id, bool Success, int Browser)> responses =
            System.Threading.Channels.Channel.CreateUnbounded<(int, bool, int)>();

        public void OnDevToolsMethodResult(IBrowser browser, int id, bool success, Stream result) =>
            responses.Writer.TryWrite((id, success, browser.Identifier));
        public void Dispose() { }

        internal static async Task VerifyDetachAsync(IWebBrowser view)
        {
            var browser = view.GetBrowser();
            var host = browser.GetHost();
            int id = browser.Identifier;
            using var live = new DevToolsProbe();
            using var removed = new DevToolsProbe();
            using var active = await Cef.UIThreadTaskFactory.StartNew(() => host.AddDevToolsMessageObserver(live));
            using var retired = await Cef.UIThreadTaskFactory.StartNew(() => host.AddDevToolsMessageObserver(removed));
            using var tools = browser.GetDevToolsClient();
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
            if (!live.attached || !removed.attached || live.attachedId != id || removed.attachedId != id ||
                live.attachCount != 1 || removed.attachCount != 1)
                throw new InvalidOperationException("DevTools observer attachment");
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                retired.Dispose();
                retired.Dispose();
            });
            await tools.Runtime.EvaluateAsync("console.log('fixture-typed')").WaitAsync(Timeout);
            if (!live.observed || removed.observed || removed.message)
                throw new InvalidOperationException("DevTools dispatch after unregister");
            await Cef.UIThreadTaskFactory.StartNew(() => host.CloseBrowser(true));
            int detachedId = await live.detached.Task.WaitAsync(Timeout);
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                if (detachedId != id || live.detachCount != 1 || removed.detachCount != 0)
                    throw new InvalidOperationException($"DevTools detach {detachedId}/{id}, {live.detachCount}/{removed.detachCount}");
            });
        }

        internal static async Task<List<object>> VerifyDomainsAsync(IBrowser browser, List<string> results)
        {
            using var probe = new DevToolsProbe();
            using var registration = await Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().AddDevToolsMessageObserver(probe));
            using var tools = browser.GetDevToolsClient();
            var records = new List<object>();
            async Task<T> Call<T>(object client, string name, Task<T> operation)
            {
                var response = await operation.WaitAsync(Timeout);
                var raw = await probe.responses.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
                if (!raw.Success || raw.Id <= 0 || raw.Browser != browser.Identifier ||
                    response is DevToolsMethodResponse method && (!method.Success || method.MessageId != raw.Id))
                    throw new InvalidOperationException("DevTools response mismatch " + name);
                var type = client.GetType();
                var token = type.GetMethod(name).MetadataToken;
                records.Add(new { type = type.FullName, name, token = $"0x{token:x8}", id = raw.Id });
                return response;
            }
            void EventSeen(object client, string name, string command)
            {
                if (!probe.events.ContainsKey(command)) { throw new InvalidOperationException("Missing event " + command); }
                var type = client.GetType();
                records.Add(new { type = type.FullName, name, token = $"0x{type.GetEvent(name).MetadataToken:x8}", command });
            }

            var console = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tools.Runtime.ConsoleAPICalled += (_, e) =>
            {
                if (e.Args.FirstOrDefault()?.Value?.ToString() == "fixture-domain") { console.TrySetResult(true); }
            };
            var page = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var network = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dom = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            tools.Page.FrameAttached += (_, e) => page.TrySetResult(e.FrameId);
            tools.Network.RequestWillBeSent += (_, e) =>
            {
                if (e.Request.Url.EndsWith("/frame-delay?domain")) { network.TrySetResult(e.FrameId); }
            };
            tools.DOM.AttributeModified += (_, e) =>
            {
                if (e.Name == "data-domain" && e.Value == "verified") { dom.TrySetResult(e.NodeId); }
            };
            tools.Target.TargetCreated += (_, e) =>
            {
                if (e.TargetInfo.Type == "page") { target.TrySetResult(e.TargetInfo.TargetId); }
            };
            await Call(tools.Runtime, nameof(tools.Runtime.EnableAsync), tools.Runtime.EnableAsync());
            await Call(tools.Page, nameof(tools.Page.EnableAsync), tools.Page.EnableAsync());
            await Call(tools.Network, nameof(tools.Network.EnableAsync), tools.Network.EnableAsync());
            await Call(tools.DOM, nameof(tools.DOM.EnableAsync), tools.DOM.EnableAsync());
            await Call(tools.Target, nameof(tools.Target.SetDiscoverTargetsAsync), tools.Target.SetDiscoverTargetsAsync(true));
            var targets = await Call(tools.Target, nameof(tools.Target.GetTargetsAsync), tools.Target.GetTargetsAsync());
            var id = await target.Task.WaitAsync(Timeout);
            if (!targets.TargetInfos.Any(t => t.TargetId == id)) { throw new InvalidOperationException("Target discovery"); }
            await Call(tools.Target, nameof(tools.Target.SetDiscoverTargetsAsync), tools.Target.SetDiscoverTargetsAsync(false));
            var tree = await Call(tools.Page, nameof(tools.Page.GetFrameTreeAsync), tools.Page.GetFrameTreeAsync());
            var document = await Call(tools.DOM, nameof(tools.DOM.GetDocumentAsync), tools.DOM.GetDocumentAsync());
            var body = await Call(tools.DOM, nameof(tools.DOM.QuerySelectorAsync), tools.DOM.QuerySelectorAsync(document.Root.NodeId, "body"));
            await Call(tools.DOM, nameof(tools.DOM.SetAttributeValueAsync), tools.DOM.SetAttributeValueAsync(body.NodeId, "data-domain", "verified"));
            if (body.NodeId <= 0 || await dom.Task.WaitAsync(Timeout) != body.NodeId)
                throw new InvalidOperationException("DOM attribute event");
            var response = await Call(tools.Runtime, nameof(tools.Runtime.EvaluateAsync), tools.Runtime.EvaluateAsync("""
                (() => {
                    console.log('fixture-domain');
                    const frame = document.createElement('iframe');
                    frame.id = 'domain-probe';
                    frame.src = '/frame-delay?domain';
                    return new Promise(resolve => {
                        frame.onload = () => resolve(location.href);
                        document.body.append(frame);
                    });
                })()
                """, returnByValue: true, awaitPromise: true));
            await console.Task.WaitAsync(Timeout);
            var frameId = await page.Task.WaitAsync(Timeout);
            if (response.Result.Value?.ToString() != tree.FrameTree.Frame.Url || string.IsNullOrEmpty(frameId) ||
                await network.Task.WaitAsync(Timeout) != frameId)
                throw new InvalidOperationException("Page, Network and Runtime disagree on the target frame");
            await Call(tools.Runtime, nameof(tools.Runtime.EvaluateAsync), tools.Runtime.EvaluateAsync("document.getElementById('domain-probe').remove(); document.body.removeAttribute('data-domain')"));
            await Call(tools.DOM, nameof(tools.DOM.DisableAsync), tools.DOM.DisableAsync());
            await Call(tools.Page, nameof(tools.Page.DisableAsync), tools.Page.DisableAsync());
            await Call(tools.Network, nameof(tools.Network.DisableAsync), tools.Network.DisableAsync());
            await Call(tools.Runtime, nameof(tools.Runtime.DisableAsync), tools.Runtime.DisableAsync());
            var isolate = await Call(tools.Runtime, nameof(tools.Runtime.GetIsolateIdAsync), tools.Runtime.GetIsolateIdAsync());
            var heap = await Call(tools.Runtime, nameof(tools.Runtime.GetHeapUsageAsync), tools.Runtime.GetHeapUsageAsync());
            var counters = await Call(tools.Memory, nameof(tools.Memory.GetDOMCountersAsync), tools.Memory.GetDOMCountersAsync());
            var history = await Call(tools.Page, nameof(tools.Page.GetNavigationHistoryAsync), tools.Page.GetNavigationHistoryAsync());
            var layout = await Call(tools.Page, nameof(tools.Page.GetLayoutMetricsAsync), tools.Page.GetLayoutMetricsAsync());
            var resources = await Call(tools.Page, nameof(tools.Page.GetResourceTreeAsync), tools.Page.GetResourceTreeAsync());
            var version = await Call(tools.Browser, nameof(tools.Browser.GetVersionAsync), tools.Browser.GetVersionAsync());
            if (string.IsNullOrWhiteSpace(isolate.Id) || heap.UsedSize <= 0 || heap.TotalSize < heap.UsedSize ||
                counters.Documents < 1 || counters.Nodes < 1 || history.CurrentIndex < 0 ||
                history.Entries[history.CurrentIndex].Url != tree.FrameTree.Frame.Url ||
                layout.CssLayoutViewport.ClientWidth <= 0 || layout.CssLayoutViewport.ClientHeight <= 0 ||
                resources.FrameTree.Frame.Id != tree.FrameTree.Frame.Id || string.IsNullOrWhiteSpace(version.ProtocolVersion) ||
                string.IsNullOrWhiteSpace(version.Product))
                throw new InvalidOperationException("DevTools isolate, memory, navigation or version mismatch");
            await Call(tools.Performance, nameof(tools.Performance.EnableAsync), tools.Performance.EnableAsync());
            var metrics = await Call(tools.Performance, nameof(tools.Performance.GetMetricsAsync), tools.Performance.GetMetricsAsync());
            await Call(tools.Performance, nameof(tools.Performance.DisableAsync), tools.Performance.DisableAsync());
            if (!metrics.Metrics.Any(metric => metric.Name == "Documents" && metric.Value >= 1))
                throw new InvalidOperationException("DevTools performance counters");
            EventSeen(tools.Page, nameof(tools.Page.FrameAttached), "Page.frameAttached");
            EventSeen(tools.Network, nameof(tools.Network.RequestWillBeSent), "Network.requestWillBeSent");
            EventSeen(tools.DOM, nameof(tools.DOM.AttributeModified), "DOM.attributeModified");
            EventSeen(tools.Target, nameof(tools.Target.TargetCreated), "Target.targetCreated");
            EventSeen(tools.Runtime, nameof(tools.Runtime.ConsoleAPICalled), "Runtime.consoleAPICalled");
            results.Add("devtools.domains");
            return records;
        }

        internal static async Task VerifyAsync(IBrowser browser, List<string> results)
        {
            using var observer = new DevToolsProbe();
            using var registration = await Cef.UIThreadTaskFactory.StartNew(() =>
                browser.GetHost().AddDevToolsMessageObserver(observer));
            using var tools = browser.GetDevToolsClient();
            IDevToolsClient client = tools;
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
            var receiver = await tools.Runtime.EvaluateAsync("({})").WaitAsync(Timeout);
            var bytes = await client.ExecuteDevToolsMethodAsync<CallFunctionOnResponse>("Runtime.callFunctionOn",
                new Dictionary<string, object>
                {
                    ["objectId"] = receiver.Result.ObjectId,
                    ["functionDeclaration"] = "function (data) { return data.join(','); }",
                    ["arguments"] = new[] { new Dictionary<string, object> { ["value"] = new byte[] { 0, 127, 128, 255 } } }
                }).WaitAsync(Timeout);
            await tools.Runtime.ReleaseObjectAsync(receiver.Result.ObjectId).WaitAsync(Timeout);
            if (bytes.Result.Value?.ToString() != "0,127,128,255")
                throw new InvalidOperationException("DevTools nested byte values");
            var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int typed = 0, raw = 0, errors = 0;
            void Typed(object sender, ConsoleAPICalledEventArgs e)
            {
                if (e.Args.FirstOrDefault()?.Value?.ToString() is string text && text is "fixture-typed" or "fixture-raw")
                {
                    typed++;
                    delivered.TrySetResult(text == "fixture-typed");
                }
            }
            void Raw(object sender, DevToolsEventArgs e)
            {
                if (e.EventName == Event && e.ParametersAsJsonString.Contains("fixture-raw"))
                {
                    raw++;
                    throw new InvalidOperationException("fixture-handler");
                }
            }
            void Failed(object sender, DevToolsErrorEventArgs e)
            {
                if (e.EventName == Event && e.Exception.Message == "fixture-handler" && e.Json.Contains("fixture-raw"))
                    errors++;
            }
            client.AddEventHandler<ConsoleAPICalledEventArgs>(Event, Typed);
            var evaluation = await client.ExecuteDevToolsMethodAsync<EvaluateResponse>("Runtime.evaluate",
                new Dictionary<string, object> { ["expression"] = "console.log('fixture-typed'); 'answer'" }).WaitAsync(Timeout);
            if (evaluation.Result.Value?.ToString() != "answer" || !await delivered.Task.WaitAsync(Timeout))
                throw new InvalidOperationException($"Typed DevTools response {evaluation.Result.Value}, events {typed}");
            client.RemoveEventHandler<ConsoleAPICalledEventArgs>(Event, Typed);
            client.DevToolsEvent += Raw;
            client.DevToolsEventError += Failed;
            await tools.Runtime.EvaluateAsync("console.log('fixture-raw')").WaitAsync(Timeout);
            client.DevToolsEvent -= Raw;
            client.DevToolsEventError -= Failed;
            await tools.Runtime.EvaluateAsync("console.log('fixture-raw')").WaitAsync(Timeout);
            await tools.Runtime.DisableAsync().WaitAsync(Timeout);
            if (typed != 1 || raw != 1 || errors != 1 || !observer.attached || !observer.message || !observer.observed)
                throw new InvalidOperationException($"DevTools callbacks {typed}/{raw}/{errors} {observer.attached}/{observer.message}/{observer.observed}");
            results.Add("devtools.events");
        }
    }
}
