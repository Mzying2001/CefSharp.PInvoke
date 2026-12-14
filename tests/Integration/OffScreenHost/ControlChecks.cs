using CefSharp;
using CefSharp.OffScreen;
using System;
using System.Threading.Tasks;

namespace OffScreenHost
{
    internal static partial class ControlChecks
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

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
            var failure = await browser.LoadUrlAsync(new Uri(new Uri(url), "/request-failure").AbsoluteUri).WaitAsync(Timeout);
            if (failure.Success || failure.ErrorCode != await failed.Task.WaitAsync(Timeout))
            {
                throw new InvalidOperationException($"Load error was not propagated: {failure.ErrorCode}.");
            }
            var recovered = await browser.LoadUrlAsync(url).WaitAsync(Timeout);
            if (!recovered.Success) { throw new InvalidOperationException($"Recovery failed: {recovered.ErrorCode}."); }
            var reloaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.FrameLoadEnd += (_, args) =>
            {
                if (args.Frame.IsMain && args.Url == url) { reloaded.TrySetResult(args.HttpStatusCode); }
            };
            browser.GetBrowser().Reload(false);
            if (await reloaded.Task.WaitAsync(Timeout) != 200) { throw new InvalidOperationException("Reload failed."); }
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
