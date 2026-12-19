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

        public void OnDevToolsAgentAttached(IBrowser browser) => attached = Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
        public void OnDevToolsAgentDetached(IBrowser browser) { }
        public void OnDevToolsMethodResult(IBrowser browser, int id, bool success, Stream result) { }
        public void Dispose() { }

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
