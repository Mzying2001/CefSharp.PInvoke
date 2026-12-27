using CefSharp;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static class NetworkProbe
    {
        public delegate Task RunBrowser(RequestContext context, IRequestHandler handler, Func<IWebBrowser, Task> verify);

        public static async Task VerifyAsync(string url, List<string> results, RunBrowser run, string sandboxOutput = null)
        {
            var handler = new ResourceFixture.ContextHandler();
            using (var context = new RequestContext(handler))
            {
                var renderer = new BrowserScenario.RendererEvents();
                await run(context, renderer, view => VerifyRequestsAsync(view, context, handler, renderer, url, results, sandboxOutput));
            }
            using (var context = new RequestContext())
            {
                await run(context, new BrowserScenario.RendererEvents(), DevToolsProbe.VerifyDetachAsync);
            }
            results.Add("devtools.detach");
            await BrowserScenario.VerifyCertificatesAsync(run);
            results.Add("request.certificate");
            await ControlProbe.VerifyAsync(url, results, run);
        }

        private static async Task VerifyRequestsAsync(IWebBrowser view, RequestContext context,
            ResourceFixture.ContextHandler handler, BrowserScenario.RendererEvents renderer, string url,
            List<string> results, string sandboxOutput)
        {
            var requests = new RequestFixture(() => Cef.CurrentlyOnThread(CefThreadIds.TID_IO));
            var timeout = TimeSpan.FromSeconds(10);
            var initial = await view.LoadUrlAsync(url + "?renderer=1").WaitAsync(timeout);
            if (!initial.Success) throw new InvalidOperationException("Initial renderer navigation");
            await BrowserScenario.VerifyRendererAsync(view, renderer, url, sandboxOutput);
            results.Add("request.renderer");
            var lifecycle = new FrameLifecycle(view);
            view.FrameHandler = lifecycle;
            await FrameCommands.VerifyAsync(view, url, results);
            await lifecycle.VerifyAsync(url, results);
            view.FrameHandler = null;
            view.RequestHandler = requests;
            await ResourceFixture.RegisterAsync(url, context, handler);
            var loaded = await view.LoadUrlAsync(url + "?network=1").WaitAsync(timeout);
            if (!loaded.Success || !requests.MainNavigation) throw new InvalidOperationException("Network navigation");
            await BrowserScenario.WaitForScriptContextAsync(view);
            Task<JavascriptResponse> Evaluate(string script) => view.EvaluateScriptAsPromiseAsync(script, timeout);
            var first = await Evaluate("""
                const get = async path => (await fetch(path, {cache:'no-store'})).text();
                return await get('/scheme-resource') + ':' + await get('/context-resource');
                """);
            view.ResourceRequestHandlerFactory = new ResourceFixture.Factory();
            await requests.Resources.VerifyAsync(Evaluate, () => view.LoadUrlAsync(url + "?resource-navigation=1"));
            await BrowserScenario.WaitForScriptContextAsync(view);
            results.Add("network.resource");
            if (first.Result is not "one-two-three:one-two-three" ||
                !await Cef.UIThreadTaskFactory.StartNew(context.ClearSchemeHandlerFactories).WaitAsync(timeout))
                throw new InvalidOperationException("Scheme/context selection " + first.Result + first.Message);
            // CEF forwards factory updates to IO. Queue behind the removal before issuing a new request.
            await Cef.IOThreadTaskFactory.StartNew(() => { }).WaitAsync(timeout);
            var cleared = await Evaluate("return (await fetch('/scheme-resource?cleared=1', {cache:'no-store'})).status;");
            if (cleared.Result is not 404) throw new InvalidOperationException("Scheme clear " + cleared.Result);
            results.Add("network.scheme");
            await requests.VerifyAsync(Evaluate);
            results.Add("network.request");
            await requests.VerifyFilterAsync(Evaluate);
            results.Add("network.filter");
            foreach (bool allow in new[] { false, true })
            {
                requests.AllowCredentials = allow;
                var result = await Evaluate("const r = await fetch('/basic-auth', {cache:'no-store'}); return r.status + ':' + await r.text();");
                if (result.Result as string != (allow ? "200:authenticated" : "401:") || requests.Credentials != (allow ? 2 : 1))
                    throw new InvalidOperationException($"Browser authentication {allow}/{requests.Credentials}: {result.Result} {result.Message}");
            }
            await BrowserScenario.VerifyUrlAuthAsync(url);
            results.Add("request.auth");

            var resolved = await context.ResolveHostAsync(new Uri("http://localhost/")).WaitAsync(timeout);
            if (resolved.Result != CefErrorCode.None || !resolved.ResolvedIpAddresses.Any(ip =>
                System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(ip))))
                throw new InvalidOperationException("Expected loopback address");
            var failed = await context.ResolveHostAsync(new Uri("http://nonexistent.invalid/")).WaitAsync(timeout);
            if (failed.Result == CefErrorCode.None || failed.ResolvedIpAddresses?.Count > 0)
                throw new InvalidOperationException("Expected resolver failure");
            var resolver = new TaskResolveCallback();
            using (IResolveCallback callback = resolver)
            {
                if (callback.IsDisposed) throw new InvalidOperationException("Disposed new resolver");
                callback.OnResolveCompleted(CefErrorCode.None, new[] { "127.0.0.1" });
                var answer = await resolver.Task.WaitAsync(timeout);
                if (answer.Result != CefErrorCode.None || answer.ResolvedIpAddresses.Single() != "127.0.0.1")
                    throw new InvalidOperationException("Resolve result");
            }
            if (!((IResolveCallback)resolver).IsDisposed) throw new InvalidOperationException("Resolver disposal");
            results.Add("network.resolve");

            var link = await Evaluate("""
                document.body.innerHTML = '<a href="/probe-tab" style="position:fixed;inset:0;z-index:9999">open</a>';
                return document.elementFromPoint(20, 20).pathname;
                """);
            if (link.Result is not "/probe-tab") throw new InvalidOperationException("Tab link hit test");
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                var host = view.GetBrowser().GetHost();
                var point = new MouseEvent(20, 20, OperatingSystem.IsMacOS() ? CefEventFlags.CommandDown : CefEventFlags.ControlDown);
                host.SendMouseClickEvent(point, MouseButtonType.Left, false, 1);
                host.SendMouseClickEvent(point, MouseButtonType.Left, true, 1);
            });
            if (!await requests.TabBlocked.Task.WaitAsync(timeout)) throw new InvalidOperationException("New tab request");
            results.Add("network.tab");
            var blocked = await view.LoadUrlAsync("probe-denied://fixture/").WaitAsync(timeout);
            if (blocked.ErrorCode != CefErrorCode.UnknownUrlScheme)
                throw new InvalidOperationException("Unexpected protocol result " + blocked.ErrorCode);
            if (!await requests.ProtocolBlocked.Task.WaitAsync(timeout)) throw new InvalidOperationException("Protocol request");
            results.Add("network.protocol");

            // The failed scheme may still report a terminal load event. Wait for this navigation's main frame.
            string destination = url + "?before-close=1";
            var returned = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            void End(object sender, FrameLoadEndEventArgs args)
            {
                if (args.Frame.IsMain && args.Url == destination) returned.TrySetResult(args.HttpStatusCode);
            }
            view.FrameLoadEnd += End;
            try
            {
                view.Load(destination);
                int status = await returned.Task.WaitAsync(timeout);
                await BrowserScenario.WaitForScriptContextAsync(view);
                var location = await view.EvaluateScriptAsync("location.href");
                if (status != 200 || location.Result as string != destination)
                    throw new InvalidOperationException($"Return from blocked protocol: {status}, {location.Result}");
            }
            finally { view.FrameLoadEnd -= End; }
            await requests.Resources.VerifyCloseAsync(Evaluate, () =>
            {
                view.Dispose();
                return Task.CompletedTask;
            });
            results.Add("network.close");
        }
    }
}
