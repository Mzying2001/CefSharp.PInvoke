using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using System;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        private sealed class PopupHandler : LifeSpanHandler
        {
            internal IWebBrowser Destination;
            internal readonly TaskCompletionSource<bool> Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<IBrowser> Created = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<int> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Closing;
            internal int CloseCount;

            protected override bool OnBeforePopup(IWebBrowser control, IBrowser browser, IFrame frame,
                string targetUrl, string targetFrameName, WindowOpenDisposition disposition, bool userGesture,
                IPopupFeatures features, IWindowInfo window, IBrowserSettings settings, ref bool noJavascriptAccess,
                out IWebBrowser newBrowser)
            {
                newBrowser = null;
                bool valid = Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && frame.IsMain && !browser.IsPopup &&
                    features.IsPopup && features.X == 40 && features.Y == 50 && features.Width == 420 && features.Height == 320;
                if (targetUrl.EndsWith("?popup=cancel", StringComparison.Ordinal))
                {
                    Cancelled.TrySetResult(valid);
                    return true;
                }
                if (!valid || !targetUrl.EndsWith("?popup=adopt", StringComparison.Ordinal)) { return true; }
                window.SetAsWindowless(IntPtr.Zero);
                newBrowser = Destination;
                return false;
            }

            protected override void OnAfterCreated(IWebBrowser control, IBrowser browser)
            {
                if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { Created.TrySetResult(browser); }
            }

            protected override bool DoClose(IWebBrowser control, IBrowser browser)
            {
                if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { Closing = browser.Identifier; }
                return false;
            }

            protected override void OnBeforeClose(IWebBrowser control, IBrowser browser)
            {
                CloseCount++;
                Closed.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && Closing == browser.Identifier ? Closing : -1);
            }
        }

        private static async Task VerifyCloseAsync(string url)
        {
            var timeout = TimeSpan.FromSeconds(10);
            var parent = new PopupHandler();
            var child = new PopupHandler();
            using var view = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false) { LifeSpanHandler = parent };
            using var destination = new ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false) { LifeSpanHandler = child };
            parent.Destination = destination;
            var initial = view.WaitForInitialLoadAsync();
            view.CreateBrowser();
            if (!(await initial.WaitAsync(timeout)).Success) { throw new InvalidOperationException("Close probe navigation"); }
            await WaitForScriptContextAsync(view);
            var browser = await parent.Created.Task.WaitAsync(timeout);
            var host = browser.GetHost();
            if (host.IsDisposed || host.GetWindowHandle() != IntPtr.Zero || host.GetOpenerWindowHandle() != IntPtr.Zero)
                throw new InvalidOperationException("Windowless parent handles");

            async Task Open(string mode)
            {
                var response = await view.EvaluateScriptAsync($"document.onclick = () => window.open('?popup={mode}', '_blank', 'popup,left=40,top=50,width=420,height=320'); true");
                if (response.Result is not true) { throw new InvalidOperationException("Popup click handler"); }
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    var point = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseClickEvent(point, MouseButtonType.Left, false, 1);
                    host.SendMouseClickEvent(point, MouseButtonType.Left, true, 1);
                });
            }

            await Open("cancel");
            if (!await parent.Cancelled.Task.WaitAsync(timeout) || child.Created.Task.IsCompleted)
                throw new InvalidOperationException("Cancelled popup features");
            await Open("adopt");
            var popup = await child.Created.Task.WaitAsync(timeout);
            var adopted = popup.GetHost();
            if (!popup.IsPopup || popup.Identifier == browser.Identifier || destination.GetBrowser().Identifier != popup.Identifier ||
                adopted.GetWindowHandle() != IntPtr.Zero || adopted.GetOpenerWindowHandle() != host.GetWindowHandle())
                throw new InvalidOperationException("Adopted windowless popup and opener");
            await WaitForScriptContextAsync(destination);
            if (await Cef.UIThreadTaskFactory.StartNew(() => adopted.TryCloseBrowser()))
                throw new InvalidOperationException("Expected asynchronous popup close");
            if (await child.Closed.Task.WaitAsync(timeout) != popup.Identifier || !browser.IsValid || parent.Closed.Task.IsCompleted)
                throw new InvalidOperationException("Popup close order");
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                host.CloseBrowser(false);
                host.CloseBrowser(true);
                host.CloseBrowser(true);
            });
            if (await parent.Closed.Task.WaitAsync(timeout) != browser.Identifier)
                throw new InvalidOperationException("Parent close order");
            await Cef.UIThreadTaskFactory.StartNew(() => { });
            if (parent.CloseCount != 1 || child.CloseCount != 1 || host.IsDisposed || browser.IsValid)
                throw new InvalidOperationException($"Close counts {parent.CloseCount}, {child.CloseCount}, host disposed {host.IsDisposed}");
            view.Dispose();
            if (!host.IsDisposed) { throw new InvalidOperationException("Host survived control disposal"); }
        }

        public static void VerifyHostRelease(IBrowser browser)
        {
            var host = browser.GetHost();
            host.Dispose();
            host.Dispose();
            if (!host.IsDisposed || !browser.IsValid || !ReferenceEquals(host, browser.GetHost()))
                throw new InvalidOperationException("Independent host wrapper lifetime");
            try { host.GetWindowHandle(); }
            catch (ObjectDisposedException) { return; }
            throw new InvalidOperationException("Disposed host accepted a window query");
        }
    }
}
