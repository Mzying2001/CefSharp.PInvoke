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
        public void OnDevToolsMethodResult(IBrowser browser, int id, bool success, Stream result) { }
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

        internal static async Task VerifyDomainsAsync(IBrowser browser, List<string> results)
        {
            using var tools = browser.GetDevToolsClient();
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
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
            await tools.Page.EnableAsync().WaitAsync(Timeout);
            await tools.Network.EnableAsync().WaitAsync(Timeout);
            await tools.DOM.EnableAsync().WaitAsync(Timeout);
            await tools.Target.SetDiscoverTargetsAsync(true).WaitAsync(Timeout);
            var targets = await tools.Target.GetTargetsAsync().WaitAsync(Timeout);
            var id = await target.Task.WaitAsync(Timeout);
            if (!targets.TargetInfos.Any(t => t.TargetId == id)) { throw new InvalidOperationException("Target discovery"); }
            await tools.Target.SetDiscoverTargetsAsync(false).WaitAsync(Timeout);
            var tree = await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout);
            var document = await tools.DOM.GetDocumentAsync().WaitAsync(Timeout);
            var body = await tools.DOM.QuerySelectorAsync(document.Root.NodeId, "body").WaitAsync(Timeout);
            await tools.DOM.SetAttributeValueAsync(body.NodeId, "data-domain", "verified").WaitAsync(Timeout);
            if (body.NodeId <= 0 || await dom.Task.WaitAsync(Timeout) != body.NodeId)
                throw new InvalidOperationException("DOM attribute event");
            var response = await tools.Runtime.EvaluateAsync("""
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
                """, returnByValue: true, awaitPromise: true).WaitAsync(Timeout);
            await console.Task.WaitAsync(Timeout);
            var frameId = await page.Task.WaitAsync(Timeout);
            if (response.Result.Value?.ToString() != tree.FrameTree.Frame.Url || string.IsNullOrEmpty(frameId) ||
                await network.Task.WaitAsync(Timeout) != frameId)
                throw new InvalidOperationException("Page, Network and Runtime disagree on the target frame");
            await tools.Runtime.EvaluateAsync("document.getElementById('domain-probe').remove(); document.body.removeAttribute('data-domain')").WaitAsync(Timeout);
            await tools.DOM.DisableAsync().WaitAsync(Timeout);
            await tools.Page.DisableAsync().WaitAsync(Timeout);
            await tools.Network.DisableAsync().WaitAsync(Timeout);
            await tools.Runtime.DisableAsync().WaitAsync(Timeout);
            results.Add("devtools.domains");
        }

        internal static async Task VerifyAsync(IBrowser browser, List<string> results)
        {
            using var observer = new DevToolsProbe();
            using var registration = await Cef.UIThreadTaskFactory.StartNew(() =>
                browser.GetHost().AddDevToolsMessageObserver(observer));
            using var tools = browser.GetDevToolsClient();
            IDevToolsClient client = tools;
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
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
