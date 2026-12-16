using CefSharp;
using CefSharp.DevTools.Page;
using CefSharp.OffScreen;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        public static async Task<Dictionary<string, object>> RunAsync(ChromiumWebBrowser browser,
            Func<Task> reload, string output)
        {
            var timeout = TimeSpan.FromSeconds(10);
            var data = await browser.EvaluateScriptAsync("JSON.stringify(window.fixtureResult)", timeout);
            var count = await browser.EvaluateScriptAsync("return window.fixtureResult.count;",
                timeout: timeout, useImmediatelyInvokedFuncExpression: true);
            var promise = await browser.EvaluateScriptAsPromiseAsync("return await Promise.resolve(window.fixtureResult.count);", timeout);
            var error = await browser.EvaluateScriptAsync("throw new Error('fixture-js-error')", timeout);
            if (!data.Success || data.Result is not string json ||
                json != "{\"name\":\"CefSharp\",\"count\":42,\"ok\":true,\"entries\":[1,null,\"测试\"]}" ||
                !count.Success || count.Result is not 42 || !promise.Success || promise.Result is not 42 ||
                error.Success || error.Message?.Contains("fixture-js-error") != true)
            {
                throw new InvalidOperationException($"OffScreen script contract failed. {data.Message} {count.Message} {promise.Message} {error.Message}");
            }

            var clip = new Viewport { X = 12, Y = 8, Width = 64, Height = 40, Scale = 1 };
            File.WriteAllBytes(Path.Combine(output, "screenshot.png"), await browser.CaptureScreenshotAsync());
            File.WriteAllBytes(Path.Combine(output, "clip.png"),
                await browser.CaptureScreenshotAsync(CaptureScreenshotFormat.Png, viewport: clip));

            await reload();
            var next = await browser.EvaluateScriptAsync("location.search + ':' + window.fixtureResult.count", timeout);
            if (!next.Success || !Equals(next.Result, "?reload=1:42"))
            {
                throw new InvalidOperationException($"OffScreen reload failed. {next.Message} {next.Result}");
            }
            return new Dictionary<string, object>
            {
                ["json"] = json, ["count"] = count.Result, ["promise"] = promise.Result,
                ["exception"] = error.Message, ["afterNavigation"] = next.Result
            };
        }
    }
}
