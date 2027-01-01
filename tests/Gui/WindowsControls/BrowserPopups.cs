using CefSharp;
using CefSharp.Handler;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private static async Task VerifyToolsWindowAsync(IWebBrowser view)
        {
            var host = view.GetBrowser().GetHost();
            var previous = view.LifeSpanHandler;
            var events = new PopupLifeSpanHandler();
            view.LifeSpanHandler = events;
            try
            {
                await Cef.UIThreadTaskFactory.StartNew(() => host.ShowDevTools(null, 5, 5));
                await Within(events.First.Task, "native DevTools popup");
                var tools = await events.First.Task;
                Require(await Cef.UIThreadTaskFactory.StartNew(() => host.HasDevTools) &&
                    IsWindow(tools.GetHost().GetWindowHandle()), "DevTools native handle");
                host.CloseDevTools();
                var timeout = Stopwatch.StartNew();
                while (!events.Open.IsEmpty && timeout.Elapsed < TimeSpan.FromSeconds(10)) { await Task.Delay(30); }
                Require(events.Open.IsEmpty && !await Cef.UIThreadTaskFactory.StartNew(() => host.HasDevTools),
                    "DevTools closed and detached");
            }
            finally
            {
                view.LifeSpanHandler = previous;
                foreach (var popup in events.Open.Values) { popup.CloseBrowser(true); }
            }
        }

        private static async Task VerifyPopupIsolationAsync(IWebBrowser control, string url, Func<Task> resize, bool checkMenu = false)
        {
            var main = control.GetBrowser();
            string address = control.Address;
            var previous = control.LifeSpanHandler;
            var previousDisplay = control.DisplayHandler;
            var previousLoad = control.LoadHandler;
            var events = new PopupLifeSpanHandler();
            var display = new PopupDisplayHandler();
            var load = new PopupLoadHandler();
            control.LifeSpanHandler = events;
            control.DisplayHandler = display;
            control.LoadHandler = load;
            try
            {
                var setup = await control.EvaluateScriptAsync(@"
                    window.popupFixture = document.createElement('section');
                    popupFixture.style = 'position:fixed;inset:0;pointer-events:none;z-index:9999';
                    popupFixture.innerHTML = '<button>Open</button><a target=""_blank"">Open link</a><button>Click here</button>';
                    for (const element of popupFixture.children) {
                        element.style = 'position:absolute;inset:0 auto auto 0;width:100px;height:40px;pointer-events:auto';
                    }
                    const [openButton, link, clickButton] = popupFixture.children;
                    link.style.display = clickButton.style.display = 'none';
                    openButton.onclick = () => {
                        window.open(location.pathname + '?popup=first', '_blank', 'popup,left=40,top=50,width=420,height=320');
                        openButton.style.display = 'none';
                        link.style.display = 'block';
                    };
                    link.href = location.pathname + '?popup=second';
                    link.onclick = () => {
                        link.style.display = 'none';
                        clickButton.style.display = 'block';
                    };
                    window.popupTestClicks = 0;
                    clickButton.onclick = () => popupTestClicks++;
                    document.body.appendChild(popupFixture);
                    true");
                Require(setup.Result is true, "install popup fixture");

                await ClickBrowserAsync(control);
                await Within(events.First.Task, "window.open popup");
                var first = await events.First.Task;
                Require(events.SawFeatures, "window.open popup features");
                Require(control.GetBrowser().Identifier == main.Identifier, "window.open replaced the control browser");
                await WaitForPopupPageAsync(first, url + "?popup=first");
                await VerifyPopupCallbacksAsync(first, url + "?popup=first", display, load);
                if (checkMenu) { await VerifyPopupMenuAsync((CefSharp.Wpf.ChromiumWebBrowser)control, first); }

                await ClickBrowserAsync(control);
                await Within(events.Second.Task, "target=_blank popup");
                var second = await events.Second.Task;
                Require(first.Identifier != second.Identifier && control.GetBrowser().Identifier == main.Identifier,
                    "target=_blank replaced the control browser");
                await WaitForPopupPageAsync(second, url + "?popup=second");
                await VerifyPopupCallbacksAsync(second, url + "?popup=second", display, load);
                if (checkMenu) { await VerifyPopupMenuAsync((CefSharp.Wpf.ChromiumWebBrowser)control, second); }
                Require(control.Address == address, "popup navigation changed the control address");

                var hwnd = first.GetHost().GetWindowHandle();
                bool visible = GetWindowRect(hwnd, out var before);
                Require(visible, "popup has a native window");
                await resize();
                Require(GetWindowRect(hwnd, out var after) &&
                    after.Right - after.Left == before.Right - before.Left &&
                    after.Bottom - after.Top == before.Bottom - before.Top, "control resize changed the popup size");

                await ClickBrowserAsync(control);
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed < TimeSpan.FromSeconds(5) &&
                    !Equals((await control.EvaluateScriptAsync("popupTestClicks")).Result, 1))
                {
                    await Task.Delay(20);
                }
                Require(Equals((await control.EvaluateScriptAsync("popupTestClicks")).Result, 1),
                    "click did not reach the main page while popups were open");

                SharedOffScreen.BrowserScenario.VerifyHostRelease(first);
                await ClosePopupAsync(first, events);
                Require(second.IsValid && control.GetBrowser().Identifier == main.Identifier,
                    "closing the first popup invalidated another browser");
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    second.GetHost().CloseBrowser(false);
                    second.GetHost().CloseBrowser(true);
                });
                await WaitForPopupCloseAsync(second.Identifier, events);
                await control.EvaluateScriptAsync("popupFixture.lastChild.onclick = () => window.open('?popup=cancel'); true");
                await ClickBrowserAsync(control);
                await Within(events.Cancelled.Task, "cancel script popup");
                using var destination = new OffScreen.ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
                var redirected = new PopupLifeSpanHandler();
                destination.LifeSpanHandler = redirected;
                events.Destination = destination;
                await control.EvaluateScriptAsync("popupFixture.lastChild.onclick = () => window.open('?popup=redirect'); true");
                await ClickBrowserAsync(control);
                await Within(redirected.First.Task, "popup in separate control");
                var adopted = await redirected.First.Task;
                await WaitForPopupPageAsync(adopted, url + "?popup=redirect");
                Require(destination.GetBrowser().Identifier == adopted.Identifier && events.Open.IsEmpty,
                    "popup routed to the selected control");
                var adoptedHost = adopted.GetHost();
                Require(adoptedHost.GetWindowHandle() == IntPtr.Zero && adoptedHost.GetOpenerWindowHandle() == main.GetHost().GetWindowHandle(),
                    $"Windowless destination handles {adoptedHost.GetWindowHandle()}, opener {adoptedHost.GetOpenerWindowHandle()}, main {main.GetHost().GetWindowHandle()}");
                Require(!await Cef.UIThreadTaskFactory.StartNew(() => adoptedHost.TryCloseBrowser()), "Asynchronous adopted close");
                await WaitForPopupCloseAsync(adopted.Identifier, redirected);
                Require(control.GetBrowser().Identifier == main.Identifier && control.Address == address &&
                    (await control.EvaluateScriptAsync("popupFixture.remove(); true")).Result is true,
                    "closing the popups left the main page unusable");
            }
            finally
            {
                try
                {
                    foreach (var popup in events.Open.Values) { await ClosePopupAsync(popup, events); }
                }
                finally
                {
                    control.LifeSpanHandler = previous;
                    control.DisplayHandler = previousDisplay;
                    control.LoadHandler = previousLoad;
                }
            }
        }

        private static async Task VerifyPopupCallbacksAsync(IBrowser popup, string address, PopupDisplayHandler display, PopupLoadHandler load)
        {
            int id = popup.Identifier;
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (display.Addresses.TryGetValue(id, out var seen) && seen == address &&
                    load.States.TryGetValue(id, out var states) && states == 3) { return; }
                await Task.Delay(20);
            }
            throw new TimeoutException($"Popup {id} did not report its address and both loading states");
        }

        private sealed class PopupDisplayHandler : DisplayHandler
        {
            internal ConcurrentDictionary<int, string> Addresses { get; } = new();

            protected override void OnAddressChanged(IWebBrowser browser, AddressChangedEventArgs args)
            {
                if (args.Browser.IsPopup) { Addresses[args.Browser.Identifier] = args.Address; }
            }
        }

        private sealed class PopupLoadHandler : LoadHandler
        {
            internal ConcurrentDictionary<int, int> States { get; } = new();

            protected override void OnLoadingStateChange(IWebBrowser browser, LoadingStateChangedEventArgs args)
            {
                if (!args.Browser.IsPopup) { return; }
                int state = args.IsLoading ? 1 : 2;
                States.AddOrUpdate(args.Browser.Identifier, state, (_, seen) => seen | state);
            }
        }

        private static Task ClickBrowserAsync(IWebBrowser control) => Cef.UIThreadTaskFactory.StartNew(() =>
        {
            var host = control.GetBrowser().GetHost();
            var point = new MouseEvent(20, 20, CefEventFlags.None);
            host.SendMouseClickEvent(point, MouseButtonType.Left, false, 1);
            host.SendMouseClickEvent(point, MouseButtonType.Left, true, 1);
        });

        private static async Task WaitForPopupPageAsync(IBrowser popup, string url)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                using var frame = popup.MainFrame;
                if (frame?.Url == url && !popup.IsLoading) { return; }
                await Task.Delay(20);
            }
            throw new TimeoutException($"Popup did not load {url}");
        }

        private static async Task ClosePopupAsync(IBrowser popup, PopupLifeSpanHandler events)
        {
            int id = popup.Identifier;
            popup.CloseBrowser(forceClose: true);
            await WaitForPopupCloseAsync(id, events);
        }

        private static async Task WaitForPopupCloseAsync(int id, PopupLifeSpanHandler events)
        {
            var timer = Stopwatch.StartNew();
            while (events.Open.ContainsKey(id) && timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }
            Require(!events.Open.ContainsKey(id) && events.Closed.ContainsKey(id), "popup DoClose and OnBeforeClose order");
        }

        private sealed class PopupLifeSpanHandler : LifeSpanHandler
        {
            internal ConcurrentDictionary<int, IBrowser> Open { get; } = new();
            internal TaskCompletionSource<IBrowser> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<IBrowser> Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal IWebBrowser? Destination { get; set; }
            internal TaskCompletionSource<bool> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool SawFeatures { get; private set; }

            protected override bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
                string targetUrl, string targetFrameName, WindowOpenDisposition disposition, bool userGesture,
                IPopupFeatures popupFeatures, IWindowInfo windowInfo, IBrowserSettings browserSettings,
                ref bool noJavascriptAccess, out IWebBrowser newBrowser)
            {
                newBrowser = null!;
                if (targetUrl.EndsWith("?popup=cancel", StringComparison.Ordinal))
                {
                    Cancelled.TrySetResult(true);
                    return true;
                }
                if (targetUrl.EndsWith("?popup=redirect", StringComparison.Ordinal))
                {
                    windowInfo.SetAsWindowless(IntPtr.Zero);
                    newBrowser = Destination!;
                }
                if (targetUrl.EndsWith("?popup=first", StringComparison.Ordinal))
                    SawFeatures = popupFeatures.IsPopup && popupFeatures.X == 40 && popupFeatures.Y == 50 && popupFeatures.Width == 420 && popupFeatures.Height == 320;
                return false;
            }

            protected override void OnAfterCreated(IWebBrowser chromiumWebBrowser, IBrowser browser)
            {
                if (!browser.IsPopup) { return; }
                Open.TryAdd(browser.Identifier, browser);
                if (!First.TrySetResult(browser)) { Second.TrySetResult(browser); }
            }

            private readonly ConcurrentDictionary<int, bool> closing = new();
            internal ConcurrentDictionary<int, bool> Closed { get; } = new();

            protected override bool DoClose(IWebBrowser control, IBrowser browser)
            {
                if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && Open.ContainsKey(browser.Identifier))
                    closing.TryAdd(browser.Identifier, true);
                return false;
            }

            protected override void OnBeforeClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
            {
                if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && closing.TryRemove(browser.Identifier, out _))
                    Closed.TryAdd(browser.Identifier, true);
                Open.TryRemove(browser.Identifier, out _);
            }
        }
    }
}
