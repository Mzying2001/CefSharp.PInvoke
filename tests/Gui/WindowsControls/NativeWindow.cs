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

        private static async Task VerifyNativeWindowAsync(CefSharp.WinForms.ChromiumWebBrowser view)
        {
            var host = view.GetBrowser().GetHost();
            var child = host.GetWindowHandle();
            var thread = GetWindowThreadProcessId(child, out _);
            HashSet<IntPtr> Visible()
            {
                var found = new HashSet<IntPtr>();
                EnumThreadWindows(thread, (w, _) =>
                {
                    if (IsWindowVisible(w)) found.Add(w);
                    return true;
                }, IntPtr.Zero);
                return found;
            }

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
                var before = Visible();
                host.SendMouseClickEvent(20, 20, MouseButtonType.Left, false, 1, CefEventFlags.None);
                host.SendMouseClickEvent(20, 20, MouseButtonType.Left, true, 1, CefEventFlags.None);
                await WaitForNativeAsync(() => Visible().Except(before).Any(), "Native select popup");
                var popup = Visible().Except(before).Single();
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
