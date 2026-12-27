using CefSharp;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    internal sealed class HostOperations : IFindHandler
    {
        private readonly TaskCompletionSource<int> matches = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnFindResult(IWebBrowser control, IBrowser browser, int identifier, int count,
            CefSharp.Structs.Rect selectionRect, int activeMatchOrdinal, bool finalUpdate)
        {
            if (finalUpdate) { matches.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) ? count : -1); }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDesktopWindow();

        private static void Unsupported(Action action)
        {
            try { action(); }
            catch (PlatformNotSupportedException) { return; }
            throw new InvalidOperationException("Expected a Windows-specific operation");
        }

        private static void VerifyWindows(IBrowserHost host)
        {
            using IWindowInfo info = new WindowInfo();
            var bounds = new CefSharp.Structs.Rect(5, 6, 100, 101);
            var parent = OperatingSystem.IsWindows() ? GetDesktopWindow() : new IntPtr(1);
            if (OperatingSystem.IsWindows())
            {
                info.SetAsChild(parent);
                if (parent == IntPtr.Zero || info.ParentWindowHandle != parent || info.Style != 0x56010000 ||
                    info.X != 0 || info.Y != 0 || info.Width <= 0 || info.Height <= 0)
                    throw new InvalidOperationException($"Child window style {info.Style:X}, bounds {info.Width}x{info.Height}");
            }
            else
            {
                info.X = 17;
                Unsupported(() => info.SetAsChild(parent));
                Unsupported(() => host.SendKeyEvent(-1, 0, 0));
                if (info.X != 17 || info.Style != 0 || info.ParentWindowHandle != IntPtr.Zero || info.Width != 0)
                    throw new InvalidOperationException("Rejected window options modified the wrapper");
            }
            info.SetAsChild(parent, bounds);
            if ((info.X, info.Y, info.Width, info.Height) != (5, 6, 100, 101) || info.Style != 0x56010000 ||
                info.ParentWindowHandle != parent || info.WindowlessRenderingEnabled)
                throw new InvalidOperationException("Child rectangle");
            info.SetAsChild(parent, 5, 6, 100, 101);
            if ((info.X, info.Y, info.Width, info.Height) != (5, 6, 95, 95) || info.ParentWindowHandle != parent)
                throw new InvalidOperationException("Child edges");
            info.SetAsPopup(parent, "Popup 标题");
            if (info.Style != 0x16cf0000 || info.ParentWindowHandle != parent || info.WindowName != "Popup 标题" ||
                info.X != int.MinValue || info.Y != int.MinValue || info.Width != int.MinValue || info.Height != int.MinValue)
                throw new InvalidOperationException("Popup defaults");
            if (!OperatingSystem.IsWindows())
            {
                using var view = new CefSharp.OffScreen.ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
                using var settings = new BrowserSettings();
                var adapter = ((CefSharp.Internals.IWebBrowserInternal)view).BrowserAdapter;
                Unsupported(() => adapter.CreateBrowser(info, settings, null, "about:blank"));
                info.SetAsChild(parent, bounds);
                Unsupported(() => adapter.CreateBrowser(info, settings, null, "about:blank"));
                if (view.IsBrowserInitialized) throw new InvalidOperationException("Unexpected native window");
            }
        }

        private static async Task VerifyToolsAsync(IBrowserHost host)
        {
            async Task WaitForState(bool open)
            {
                for (int i = 0; i < 200; i++)
                {
                    if (await Cef.UIThreadTaskFactory.StartNew(() => host.HasDevTools == open)) { return; }
                    await Task.Delay(25);
                }
                throw new TimeoutException($"Expected DevTools attached = {open}");
            }

            await WaitForState(false);
            try
            {
                await Cef.UIThreadTaskFactory.StartNew(() => host.ShowDevTools(null, 5, 5));
                await WaitForState(true);
            }
            finally { host.CloseDevTools(); }
            await WaitForState(false);
        }

        internal static async Task VerifyAsync(IWebBrowser view, List<string> results)
        {
            var browser = view.GetBrowser();
            var host = browser.GetHost();
            bool offscreen = view is CefSharp.OffScreen.ChromiumWebBrowser;
            string word = offscreen ? "cefoffscreenword" : host.WindowRenderingDisabled ? "cefwpfword" : "cefformsword";
            if (offscreen)
            {
                await VerifyToolsAsync(host);
                results.Add("host.tools");
            }
            await SpellingProbe.VerifyAsync(view, results);
            var previous = view.FindHandler;
            var find = new HostOperations();
            view.FindHandler = find;
            try
            {
                var setup = await view.EvaluateScriptAsync(@"(() => {
                    const probe = document.createElement('div');
                    probe.id = 'host-probe';
                    probe.style = 'position:fixed;left:0;top:0;z-index:9999;background:white;color:black';
                    probe.innerHTML = 'uniqueProbe uniqueProbe uniqueprobe<input spellcheck=false>';
                    document.body.appendChild(probe);
                    probe.lastChild.focus();
                    return probe.offsetWidth > 0;
                })()");
                if (setup.Result is not true) { throw new InvalidOperationException("Host probe layout"); }
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    VerifyWindows(host);
                    host.NotifyMoveOrResizeStarted();
                    host.NotifyScreenInfoChanged();
                    host.AddWordToDictionary(word);
                    host.ReplaceMisspelling("corrected");
                    int zoom = Cef.MapChromeCommandNameToId("IDC_ZOOM_PLUS");
                    if (zoom <= 0 || host.CanExecuteChromeCommand(-1)) { throw new InvalidOperationException("Chrome command ID"); }
                    double before = host.GetZoomLevel();
                    bool enabled = host.CanExecuteChromeCommand(zoom);
                    host.ExecuteChromeCommand(zoom, WindowOpenDisposition.CurrentTab);
                    double after = host.GetZoomLevel();
                    if (enabled ? after <= before : after != before)
                        throw new InvalidOperationException($"Zoom command enabled {enabled}, before {before}, after {after}");
                    if (enabled)
                    {
                        host.SetZoomLevel(before);
                        results.Add("host.zoomCommand");
                    }
                    host.Find("uniqueProbe", true, true, false);
                });
                if (await find.matches.Task.WaitAsync(TimeSpan.FromSeconds(10)) != 2)
                    throw new InvalidOperationException("Case-sensitive host find");
                host.StopFinding(true);
                var result = await view.EvaluateScriptAsync("document.querySelector('#host-probe input').value === '' && getSelection().isCollapsed");
                if (result.Result is not true || !browser.IsValid) { throw new InvalidOperationException("Stop finding or unsolicited editing"); }
                if (host.WindowRenderingDisabled)
                {
                    await view.EvaluateScriptAsync("document.querySelector('#host-probe input').focus()");
                    host.SetFocus(true);
                    host.SendKeyEvent(0x102, 'w', 0x110001);
                    for (int i = 0; ; i++)
                    {
                        if ((await view.EvaluateScriptAsync("document.querySelector('#host-probe input').value")).Result is "w") { break; }
                        if (i == 100) { throw new TimeoutException("WM_CHAR did not reach the focused input"); }
                        await Task.Delay(20);
                    }
                }
                if (host.WindowRenderingDisabled) { results.Add("host.winmessage"); }
                results.AddRange(new[] { "host.windows", "host.explicitBounds", "host.commands", "host.find", "host.notifications", "host.dictionary.noSelection" });
            }
            finally
            {
                view.FindHandler = previous;
                await view.EvaluateScriptAsync("document.getElementById('host-probe')?.remove()");
            }
        }
    }
}
