using CefSharp;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class NetworkProbe : IDisposable
    {
        private readonly ResourceFixture.ContextHandler handler = new();
        private readonly RequestFixture requests = new(() => Cef.CurrentlyOnThread(CefThreadIds.TID_IO));
        public RequestContext Context { get; }
        public IRequestHandler Requests => requests;

        public NetworkProbe() => Context = new RequestContext(handler);

        public void Dispose() => Context.Dispose();

        public async Task VerifyAsync(IWebBrowser view, string url, List<string> results)
        {
            var timeout = TimeSpan.FromSeconds(10);
            await ResourceFixture.RegisterAsync(url, Context, handler);
            var loaded = await view.LoadUrlAsync(url + "?network=1").WaitAsync(timeout);
            if (!loaded.Success || !requests.MainNavigation) throw new InvalidOperationException("Network navigation");
            await BrowserScenario.WaitForScriptContextAsync(view);
            Task<JavascriptResponse> Evaluate(string script) => view.EvaluateScriptAsPromiseAsync(script, timeout);
            var first = await Evaluate("""
                const get = async path => (await fetch(path, {cache:'no-store'})).text();
                return await get('/scheme-resource') + ':' + await get('/context-resource');
                """);
            if (first.Result is not "one-two-three:one-two-three" || !Context.ClearSchemeHandlerFactories())
                throw new InvalidOperationException("Scheme/context selection " + first.Result + first.Message);
            var cleared = await Evaluate("return (await fetch('/scheme-resource', {cache:'no-store'})).status;");
            if (cleared.Result is not 404) throw new InvalidOperationException("Scheme clear " + cleared.Result);
            results.Add("network.scheme");
            await requests.VerifyAsync(Evaluate);
            results.Add("network.request");

            var resolved = await Context.ResolveHostAsync(new Uri("http://localhost/")).WaitAsync(timeout);
            if (resolved.Result != CefErrorCode.None || !resolved.ResolvedIpAddresses.Any(ip =>
                System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(ip))))
                throw new InvalidOperationException("Expected loopback address");
            var failed = await Context.ResolveHostAsync(new Uri("http://nonexistent.invalid/")).WaitAsync(timeout);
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
            await view.EvaluateScriptAsync("location.href='probe-denied://fixture/'; true");
            if (!await requests.ProtocolBlocked.Task.WaitAsync(timeout)) throw new InvalidOperationException("Protocol request");
            results.Add("network.protocol");
        }
    }
}
