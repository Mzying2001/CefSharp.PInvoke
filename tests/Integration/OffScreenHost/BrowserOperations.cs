using CefSharp;
using CefSharp.DevTools;
using CefSharp.OffScreen;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OffScreenHost
{
    internal static partial class ControlChecks
    {
        private static async Task VerifyToolsAsync(ChromiumWebBrowser browser, ChromiumWebBrowser second,
            RequestFixture requests, Func<string, Task<JavascriptResponse>> evaluate, string url, string directory)
        {
            using var tools = browser.GetDevToolsClient();
            using var otherTools = second.GetDevToolsClient();
            static async Task<string> Execute(DevToolsClient client, string method, string? json)
            {
                var args = json == null ? null : (Dictionary<string, object>)ReadJson(JsonSerializer.Deserialize<JsonElement>(json));
                return (await client.ExecuteDevToolsMethodAsync(method, args)).ResponseAsJsonString;
            }
            var devTools = await DevToolsFixture.VerifyAsync(
                (method, args) => Execute(tools, method, args), (method, args) => Execute(otherTools, method, args),
                handler => tools.DevToolsEvent += handler, handler => tools.DevToolsEvent -= handler,
                () => NavigateAsync(browser, url + "?devtools=first"));

            const string parameters = """{"expression":"new Promise(() => {})","awaitPromise":true}""";
            var pending = Execute(otherTools, "Runtime.evaluate", parameters);
            await Execute(otherTools, "Page.enable", null).WaitAsync(Timeout);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var timed = pending.WaitAsync(deadline.Token);
            try { await timed; }
            catch (OperationCanceledException) when (timed.IsCanceled) { }
            DevToolsFixture.Require(timed.IsCanceled && !pending.IsCompleted, "DevTools wait deadline");
            second.RequestHandler = requests;
            await requests.Resources.VerifyCloseAsync(evaluate, () => Task.Run(second.Dispose));
            bool settled = false;
            try { await DevToolsFixture.Wait(pending, "DevTools close"); }
            catch (DevToolsClientException error) when (error.Response?.Code == -32000) { settled = true; }
            DevToolsFixture.Require(settled, "The browser must settle the in-flight command on close.");
            await File.WriteAllTextAsync(Path.Combine(directory, "devtools.json"),
                JsonSerializer.Serialize(new { devTools, timedOut = timed.IsCanceled, closeSettled = settled }));
        }

        private static async Task VerifyDownloadsAsync(ChromiumWebBrowser browser, string url, string directory)
        {
            var downloads = new DownloadFixture(url, directory, () => Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
            browser.DownloadHandler = downloads;
            var downloadReport = await downloads.VerifyAsync(Start, Click);
            await downloads.VerifyCloseAsync(Start, async () =>
            {
                var native = browser.GetBrowser();
                native.GetHost().CloseBrowser(true);
                using var deadline = new CancellationTokenSource(Timeout);
                while (!native.IsDisposed) { await Task.Delay(10, deadline.Token); }
            });
            await File.WriteAllTextAsync(Path.Combine(directory, "downloads.json"),
                JsonSerializer.Serialize(new { downloadReport, closeReleased = true }));

            Task Start(string address)
            {
                browser.GetBrowser().GetHost().StartDownload(address);
                return Task.CompletedTask;
            }

            async Task Click(string address)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int expected = address.EndsWith("-deny", StringComparison.Ordinal) ? 0x45AC31 : 0x805EAC;
                void Paint(object? sender, OnPaintEventArgs frame)
                {
                    if (!frame.IsPopup && frame.Width > 20 && frame.Height > 20 &&
                        (System.Runtime.InteropServices.Marshal.ReadInt32(frame.BufferHandle, (20 * frame.Width + 20) * 4) & 0xffffff) == expected)
                    {
                        ready.TrySetResult();
                    }
                }
                browser.Paint += Paint;
                try
                {
                    var response = await browser.LoadUrlAsync(address.Replace("/download?", "/download-link?")).WaitAsync(Timeout);
                    if (!response.Success) { throw new InvalidOperationException("Could not load download link."); }
                    await ready.Task.WaitAsync(Timeout);
                }
                finally { browser.Paint -= Paint; }
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    var host = browser.GetBrowser().GetHost();
                    var mouse = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseMoveEvent(mouse, false);
                    host.SendMouseClickEvent(mouse, MouseButtonType.Left, false, 1);
                    host.SendMouseClickEvent(mouse, MouseButtonType.Left, true, 1);
                });
            }
        }

        private static object ReadJson(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(item => item.Name, item => ReadJson(item.Value)),
            JsonValueKind.Array => value.EnumerateArray().Select(ReadJson).ToArray(),
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.Null => null!,
            _ => value.GetBoolean()
        };
    }
}
