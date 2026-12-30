using CefSharp;
using CefSharp.RenderProcess;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class RenderProcessProbe(bool checkExpired) : IRenderProcessHandler
    {
        private const string Source = "https://fixture.invalid/v8.js";
        private const string Throw = "throw new Error('v8-probe')";
        private readonly Dictionary<int, (string Frame, int Count)> released = new();
        private int initialized, thread;
        private IV8Context retired;

        public void OnWebKitInitialized()
        {
            initialized++;
            thread = Environment.CurrentManagedThreadId;
        }

        public void OnContextCreated(IBrowser browser, IFrame frame, IV8Context context)
        {
            if (frame.Name != "v8-first" && frame.Name != "v8-next") return;
            // The official API forbids keeping the wrapper beyond release.
            bool? expired = checkExpired && frame.Name == "v8-next"
                ? retired != null && !retired.Execute("globalThis.invalid = true", Source, 1, out _)
                : null;
            released.TryGetValue(browser.Identifier, out var previous);
            bool failed = !context.Execute(Throw, Source, 7, out var error);
            var data = JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId, browser = browser.Identifier, frame = frame.Identifier,
                initialized, sameThread = thread == Environment.CurrentManagedThreadId, expired,
                failed, error, previous = previous.Frame, count = previous.Count
            });
            if (!context.Execute("globalThis.v8Probe = " + data, Source, 1, out var successError) || successError != null)
                return;
        }

        public void OnContextReleased(IBrowser browser, IFrame frame, IV8Context context)
        {
            if (frame.Name != "v8-first" || thread != Environment.CurrentManagedThreadId) return;
            released[browser.Identifier] = (frame.Identifier, released.GetValueOrDefault(browser.Identifier).Count + 1);
            if (checkExpired) retired = context;
        }

        public static async Task<object> VerifyAsync(IWebBrowser control, string url)
        {
            var timeout = TimeSpan.FromSeconds(10);
            if (!(await control.LoadUrlAsync(url + "?v8=1").WaitAsync(timeout)).Success)
                throw new InvalidOperationException("V8 navigation failed");
            await BrowserScenario.WaitForScriptContextAsync(control);
            var browser = control.GetBrowser();
            string previous = null;
            int pid = 0;
            var observations = new List<JsonElement>();
            foreach (string name in new[] { "v8-first", "v8-next" })
            {
                var result = await control.EvaluateScriptAsPromiseAsync($$"""
                    const f = document.createElement('iframe');
                    f.name = '{{name}}';
                    f.srcdoc = '<body>v8</body>';
                    return await new Promise(resolve => {
                        f.onload = () => resolve(JSON.stringify(f.contentWindow.v8Probe || {}));
                        document.body.append(f);
                    });
                    """, timeout);
                using var frame = browser.GetFrameByName(name);
                if (result.Result is not string json || frame == null)
                    throw new InvalidOperationException("V8 frame " + result.Message);
                using var doc = JsonDocument.Parse(json);
                var row = doc.RootElement;
                if (!row.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object ||
                    row.GetProperty("browser").GetInt32() != browser.Identifier ||
                    row.GetProperty("frame").GetString() != frame.Identifier ||
                    row.GetProperty("initialized").GetInt32() != 1 || !row.GetProperty("sameThread").GetBoolean() ||
                    row.GetProperty("expired").ValueKind == JsonValueKind.False || !row.GetProperty("failed").GetBoolean() ||
                    error.GetProperty("Message").GetString() != "Uncaught Error: v8-probe" ||
                    error.GetProperty("ScriptResourceName").GetString() != Source ||
                    error.GetProperty("SourceLine").GetString() != Throw || error.GetProperty("LineNumber").GetInt32() != 7 ||
                    error.GetProperty("EndColumn").GetInt32() <= error.GetProperty("StartColumn").GetInt32() ||
                    error.GetProperty("EndPosition").GetInt32() <= error.GetProperty("StartPosition").GetInt32())
                    throw new InvalidOperationException("V8 execution " + json);
                int renderer = row.GetProperty("pid").GetInt32();
                if (renderer <= 0 || renderer == Environment.ProcessId || previous != null &&
                    (renderer != pid || row.GetProperty("previous").GetString() != previous || row.GetProperty("count").GetInt32() != 1))
                    throw new InvalidOperationException("V8 release " + json);
                observations.Add(row.Clone());
                previous = frame.Identifier;
                pid = renderer;
                await control.EvaluateScriptAsync($"document.querySelector('iframe[name={name}]').remove()", timeout);
            }
            return new { browser = browser.Identifier, parent = Environment.ProcessId, renderer = pid, observations,
                events = new[] { "webkit", "created", "execute", "exception", "released", "recreated" } };
        }
    }
}
