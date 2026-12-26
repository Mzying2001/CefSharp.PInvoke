using CefSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static class WindowsPrint
    {
        private delegate bool VisitWindow(IntPtr window, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(VisitWindow visit, IntPtr data);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder text, int capacity);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static HashSet<IntPtr> VisibleDialogs()
        {
            var dialogs = new HashSet<IntPtr>();
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out int process);
                if (process != Environment.ProcessId || !IsWindowVisible(window)) return true;
                var name = new StringBuilder(128);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() == "#32770") dialogs.Add(window);
                return true;
            }, IntPtr.Zero);
            return dialogs;
        }

        private static async Task CancelPrintDialogAsync(HashSet<IntPtr> existing)
        {
            // CEF can block its UI thread in the Windows modal print dialog.
            for (int i = 0; i < 200; i++)
            {
                var dialogs = VisibleDialogs();
                dialogs.ExceptWith(existing);
                foreach (var dialog in dialogs)
                {
                    Trace.TraceInformation("Cancelling print dialog {0}", dialog);
                    if (!PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero)) throw new InvalidOperationException("Close print dialog");
                    return;
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
            throw new TimeoutException("No native print dialog in the browser process");
        }

        public static async Task CancelAsync(Action print)
        {
            var existing = VisibleDialogs();
            var cancelled = Task.Run(() => CancelPrintDialogAsync(existing));
            print();
            await cancelled;
        }

        internal static async Task VerifyAsync(IWebBrowser view, List<string> results)
        {
            if (!OperatingSystem.IsWindows() || (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" &&
                Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_PRINT_DIALOG") != "1")) return;

            var ready = await view.EvaluateScriptAsync(
                "window.printEvents = []; onbeforeprint = () => printEvents.push(1); onafterprint = () => printEvents.push(2); true");
            if (ready.Result is not true) throw new InvalidOperationException("Install print observers");
            await CancelAsync(view.GetBrowser().GetHost().Print);
            for (int i = 0; i < 100; i++)
            {
                if ((await view.EvaluateScriptAsync("printEvents.join()")).Result is "1,2")
                {
                    results.Add("print.windows");
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("Expected beforeprint and afterprint after cancellation");
        }
    }
}
