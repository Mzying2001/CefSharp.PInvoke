using CefSharp;
using CefSharp.Internals;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal static partial class ControlProbe
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Control: " + message);
        }

        private static async Task DownloadsAsync(IWebBrowser view, string url, List<string> results)
        {
            var directory = System.IO.Directory.CreateTempSubdirectory();
            var original = view.DownloadHandler;
            try
            {
                var downloads = new DownloadFixture(url, directory.FullName, () => Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
                view.DownloadHandler = downloads;
                using var tools = view.GetBrowser().GetDevToolsClient();
                await downloads.VerifyAsync(address =>
                {
                    view.GetBrowser().GetHost().StartDownload(address);
                    return Task.CompletedTask;
                }, async address =>
                {
                    var response = await tools.Runtime.EvaluateAsync(
                        $"var a = document.createElement('a'); a.download = ''; a.href = '{address}'; a.click()",
                        userGesture: true).WaitAsync(Timeout);
                    Require(response.ExceptionDetails == null, "download link");
                });
                results.Add("download.transfer");
            }
            finally
            {
                view.DownloadHandler = original;
                directory.Delete(true);
            }
        }

        internal static async Task VerifyAsync(string url, List<string> results, NetworkProbe.RunBrowser run)
        {
            int previous = 0;
            for (int iteration = 0; iteration < 2; iteration++)
            {
                using var context = new RequestContext();
                var pendingDialogs = new PendingDialogs();
                IWebBrowserInternal control = null;
                IBrowserAdapter adapter = null;
                await run(context, new BrowserScenario.RendererEvents(), async view =>
                {
                    control = (IWebBrowserInternal)view;
                    adapter = control.BrowserAdapter;
                    var first = await view.WaitForInitialLoadAsync().WaitAsync(Timeout);
                    var browser = view.BrowserCore;
                    Require(first.ErrorCode == CefErrorCode.None && view.IsBrowserInitialized && browser.IsValid &&
                        browser.Identifier > 0 && browser.Identifier != previous,
                        $"initialized browser {browser.Identifier}, prior {previous}, {first.ErrorCode}/{first.HttpStatusCode}");
                    previous = browser.Identifier;
                    Require(ReferenceEquals(view.RequestContext, context) &&
                        browser.GetHost().RequestContext.IsSame(context), "browser request context");
                    Require(!control.HasParent, "unexpected parent");
                    control.HasParent = true;
                    Require(control.HasParent, "parent assignment");
                    control.HasParent = false;
                    Require(!control.HasParent && control.DevToolsContext == null, "initial internal state");
                    using var marker = new System.IO.MemoryStream();
                    control.DevToolsContext = marker;
                    Require(ReferenceEquals(control.DevToolsContext, marker), "DevTools context assignment");
                    control.DevToolsContext = null;
                    Require(control.DevToolsContext == null, "DevTools context cleared");
                    Require(adapter.MethodRunnerQueue != null && adapter.JavascriptCallbackFactory != null &&
                        ReferenceEquals(adapter.MethodRunnerQueue, adapter.MethodRunnerQueue) &&
                        ReferenceEquals(adapter.JavascriptCallbackFactory, adapter.JavascriptCallbackFactory),
                        "stable binding services");
                    var next = url + "?control=" + iteration;
                    var pending = view.WaitForNavigationAsync(Timeout);
                    view.Load(next);
                    var response = await pending.WaitAsync(Timeout);
                    Require(response.Success && response.HttpStatusCode == 200, "Load " + next);
                    await BrowserScenario.WaitForScriptContextAsync(view);
                    Require((await view.EvaluateScriptAsync("location.href")).Result as string == next, "loaded URL");
                    if (iteration == 0)
                    {
                        await ScriptsAsync(view, url, results);
                        await WindowsPrint.VerifyAsync(view, results);
                        await PdfAsync(view, results);
                        await PermissionsAsync(view, results);
                        await FilesAsync(view, results);
                        await DownloadsAsync(view, url, results);
                        await DisplayAsync(view, url, results);
                    }
                    else
                    {
                        await InputAsync(view, results);
                        await HandlersAsync(view, url, results);
                    }
                    // Both probes navigate after clearing handlers. The new document needs its own V8 context.
                    await BrowserScenario.WaitForScriptContextAsync(view);
                    if (view is CefSharp.OffScreen.ChromiumWebBrowser)
                    {
                        // Windowless geometry belongs to the view, not the HWND size arguments.
                        const string viewport = "innerWidth + 'x' + innerHeight";
                        var size = (await view.EvaluateScriptAsPromiseAsync(
                            "await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))); return " + viewport + ";",
                            Timeout)).Result as string;
                        adapter.Resize(213, 157);
                        await Cef.UIThreadTaskFactory.StartNew(() => { });
                        var after = (await view.EvaluateScriptAsync(viewport)).Result as string;
                        Require(size != null && size != "213x157" && after == size, $"windowless viewport {size} -> {after}");
                        if (iteration == 1) results.Add("control.resize");
                    }
                    else if (browser.GetHost().WindowRenderingDisabled)
                    {
                        var original = (await view.EvaluateScriptAsync("innerWidth")).Result;
                        adapter.Resize(213, 157);
                        for (int i = 0; ; i++)
                        {
                            var width = (await view.EvaluateScriptAsync("innerWidth")).Result;
                            if (width is int w && original is int old && w > 0 && w < old) break;
                            if (i == 80) throw new TimeoutException($"WPF adapter resize {original} -> {width}");
                            await Task.Delay(25);
                        }
                        if (iteration == 1) results.Add("control.resize");
                    }
                    await pendingDialogs.OpenAsync(view, iteration);
                });
                await pendingDialogs.ReleaseAsync(iteration);
                Require(control.IsDisposed && adapter.IsDisposed, "control and adapter release");
            }
            results.Add("dialog.close");
            results.AddRange(new[] { "control.created", "control.context", "control.services", "control.initialLoad" });
        }
    }
}
