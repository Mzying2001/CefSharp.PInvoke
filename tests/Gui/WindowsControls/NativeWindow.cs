using CefSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        [DllImport("user32.dll")]
        private static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr state);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);

        private static async Task WaitForNativeAsync(Func<bool> condition, string description)
        {
            var timer = Stopwatch.StartNew();
            while (!condition())
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(description);
                await Task.Delay(40);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static HashSet<IntPtr> VisibleWindows(IntPtr child)
        {
            var thread = GetWindowThreadProcessId(child, out _);
            HashSet<IntPtr> found = new();
            EnumThreadWindows(thread, (w, _) =>
            {
                if (IsWindowVisible(w)) found.Add(w);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static async Task VerifyPopupMenuAsync(CefSharp.Wpf.ChromiumWebBrowser view, IBrowser popup)
        {
            var host = popup.GetHost();
            var window = host.GetWindowHandle();
            await WaitForNativeAsync(() => IsWindowVisible(window) && GetWindowRect(window, out var bounds) &&
                bounds.Right - bounds.Left > 100 && bounds.Bottom - bounds.Top > 100, "Popup window ready for input");
            host.SetFocus(true);
            // A visible HWND can precede the popup's first composited frame.
            using (var frame = popup.MainFrame)
            {
                var ready = await frame.EvaluateScriptAsPromiseAsync("""
                    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                    return document.elementFromPoint(100, 100) !== null;
                    """, TimeSpan.FromSeconds(8));
                Require(ready.Result is true, $"Popup right-click hit test failed: {ready.Message}");
            }
            host.SendMouseMoveEvent(new MouseEvent(100, 100, CefEventFlags.None), false);
            var before = VisibleWindows(window);
            host.SendMouseClickEvent(100, 100, MouseButtonType.Right, false, 1, CefEventFlags.None);
            host.SendMouseClickEvent(100, 100, MouseButtonType.Right, true, 1, CefEventFlags.None);
            await WaitForNativeAsync(() => view.ContextMenu != null || VisibleWindows(window).Except(before).Any(),
                "Popup context menu opened");
            Require(view.ContextMenu == null, "Native popup attached its context menu to the WPF opener");
            var menu = VisibleWindows(window).Except(before).Single();
            // A captured menu receives the outside click relative to its own client area.
            Require(PostMessage(menu, 0x0201, 1, -1) && PostMessage(menu, 0x0202, 0, -1), "Popup menu outside click");
            await WaitForNativeAsync(() => !IsWindowVisible(menu), "Popup context menu dismissed");
        }

        private static async Task VerifyNativeWindowAsync(CefSharp.WinForms.ChromiumWebBrowser view)
        {
            var host = view.GetBrowser().GetHost();
            var child = host.GetWindowHandle();

            var layout = await view.EvaluateScriptAsPromiseAsync("""
                const probe = document.createElement("div");
                probe.id = "native-window-check";
                probe.style = "position:fixed;top:0;left:0;z-index:2147483647";
                probe.innerHTML = '<select style="width:100px;height:60px"><option>one</option><option>two</option></select><button aria-label="native-check-1">test</button>';
                document.body.appendChild(probe);
                await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                return document.elementFromPoint(20,20) === probe.firstChild;
                """, TimeSpan.FromSeconds(8));
            Require(layout.Result is true, "Native select hit test");
            host.SetAccessibilityState(CefState.Enabled);
            try
            {
                // UI Automation must run off the STA hosting the control.
                Task InspectAsync(string label) => Task.Run(() => WaitForNativeAsync(() =>
                {
                    var root = AutomationElement.FromHandle(child);
                    return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, label)) != null;
                }, "Native accessible name " + label)).WaitAsync(TimeSpan.FromSeconds(12));
                await InspectAsync("native-check-1");
                await view.EvaluateScriptAsync("document.querySelector('#native-window-check button').setAttribute('aria-label','native-check-2')");
                await InspectAsync("native-check-2");
                view.Focus();
                host.SetFocus(true);
                var before = VisibleWindows(child);
                host.SendMouseClickEvent(20, 20, MouseButtonType.Left, false, 1, CefEventFlags.None);
                host.SendMouseClickEvent(20, 20, MouseButtonType.Left, true, 1, CefEventFlags.None);
                await WaitForNativeAsync(() => VisibleWindows(child).Except(before).Any(), "Native select popup");
                var popup = VisibleWindows(child).Except(before).Single();
                host.NotifyMoveOrResizeStarted();
                await WaitForNativeAsync(() => !IsWindowVisible(popup), "Native select dismissal");
            }
            finally
            {
                host.SetAccessibilityState(CefState.Disabled);
                await view.EvaluateScriptAsync("document.getElementById('native-window-check')?.remove()");
            }
        }
    }
}
