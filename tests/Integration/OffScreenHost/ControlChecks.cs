using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using System;
using System.Threading.Tasks;

namespace OffScreenHost
{
    internal static partial class ControlChecks
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        internal static async Task CloseAsync(string url)
        {
            var handler = new ClosingHandler();
            using var browser = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false) { LifeSpanHandler = handler };
            await StartAsync(browser);
            int id = browser.GetBrowser().Identifier;
            var pending = browser.EvaluateScriptAsync("new Promise(() => {})", Timeout);
            var barrier = await browser.EvaluateScriptAsync("42", Timeout);
            if (!barrier.Success || pending.IsCompleted) { throw new InvalidOperationException("Missing pending Promise."); }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                var host = browser.GetBrowser().GetHost();
                host.CloseBrowser(true);
                host.CloseBrowser(true);
            }).WaitAsync(Timeout);
            if (await handler.Closed.Task.WaitAsync(Timeout) != id) { throw new InvalidOperationException("Wrong closed browser."); }
            try { await pending.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (pending.IsCanceled) { }
            await Cef.UIThreadTaskFactory.StartNew(() => { }).WaitAsync(Timeout);
            if (!pending.IsCanceled || handler.Count != 1) { throw new InvalidOperationException("Unexpected close completion."); }
            Console.WriteLine("Pending Promise, repeated close and throwing lifespan callback passed.");
        }

        private sealed class ClosingHandler : LifeSpanHandler
        {
            internal TaskCompletionSource<int> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Count { get; private set; }

            protected override bool DoClose(IWebBrowser control, IBrowser browser) => false;

            protected override void OnBeforeClose(IWebBrowser control, IBrowser browser)
            {
                Count++;
                Closed.TrySetResult(browser.Identifier);
                throw new ApplicationException("fixture close callback failure");
            }
        }

        internal static async Task NavigationAsync(string url)
        {
            using var context = new RequestContext(new RequestContextSettings());
            using var browser = new ChromiumWebBrowser("about:blank", requestContext: context, automaticallyCreateBrowser: false);
            var failed = new TaskCompletionSource<CefErrorCode>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.LoadError += (_, args) =>
            {
                if (args.FailedUrl.EndsWith("/request-failure", StringComparison.Ordinal)) { failed.TrySetResult(args.ErrorCode); }
            };
            var initial = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser();
            // about:blank has no HTTP response. The upstream control maps status zero to -1.
            var blank = await initial.WaitAsync(Timeout);
            if (blank.ErrorCode != CefErrorCode.None || blank.HttpStatusCode != -1 || blank.Success)
            {
                throw new InvalidOperationException($"Blank load returned {blank.ErrorCode}, HTTP {blank.HttpStatusCode}.");
            }
            using (var actual = browser.GetBrowser().GetHost().RequestContext)
            {
                if (!actual.IsSame(context)) { throw new InvalidOperationException("Request context lost during creation."); }
            }
            // LoadUrlAsync completes on LoadError, before the failed navigation's final loading event.
            // A second LoadUrlAsync would also subscribe to that event and could consume the old result.
            var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoading(object? sender, LoadingStateChangedEventArgs args)
            {
                if (!args.IsLoading && failed.Task.IsCompleted) { settled.TrySetResult(true); }
            }
            browser.LoadingStateChanged += OnLoading;
            var failure = await browser.LoadUrlAsync(new Uri(new Uri(url), "/request-failure").AbsoluteUri).WaitAsync(Timeout);
            if (failure.Success || failure.ErrorCode != await failed.Task.WaitAsync(Timeout))
            {
                throw new InvalidOperationException($"Load error was not propagated: {failure.ErrorCode}.");
            }
            await settled.Task.WaitAsync(Timeout);
            browser.LoadingStateChanged -= OnLoading;
            var recovered = await browser.LoadUrlAsync(url).WaitAsync(Timeout);
            if (!recovered.Success) { throw new InvalidOperationException($"Recovery failed: {recovered.ErrorCode}."); }
            var reloaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.FrameLoadEnd += (_, args) =>
            {
                if (args.Frame.IsMain && args.Url == url) { reloaded.TrySetResult(args.HttpStatusCode); }
            };
            // Require a fresh HTTP response rather than a conditional cache revalidation.
            browser.GetBrowser().Reload(true);
            int status = await reloaded.Task.WaitAsync(Timeout);
            if (status != 200) { throw new InvalidOperationException($"Reload returned HTTP {status}."); }
            for (int i = 0; i < 3; i++)
            {
                var pending = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false);
                pending.CreateBrowser();
                pending.Dispose();
                pending.Dispose();
                if (!pending.IsDisposed) { throw new InvalidOperationException("Pending creation survived Dispose."); }
            }
            await Cef.UIThreadTaskFactory.StartNew(() => { }).WaitAsync(Timeout);
            Console.WriteLine("Blank, context, load failure, recovery, reload and creation races passed.");
        }
    }
}
