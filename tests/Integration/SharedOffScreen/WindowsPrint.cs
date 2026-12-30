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
        private static extern IntPtr GetDlgItem(IntPtr window, int id);
        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static HashSet<IntPtr> ProcessDialogs()
        {
            var dialogs = new HashSet<IntPtr>();
            EnumWindows((window, _) =>
            {
                GetWindowThreadProcessId(window, out int process);
                if (process != Environment.ProcessId) return true;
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
                var dialogs = ProcessDialogs();
                dialogs.ExceptWith(existing);
                foreach (var dialog in dialogs)
                {
                    // STARTF_USESHOWWINDOW can hide the first dialog of a packaged console host.
                    // A hidden print dialog can ignore WM_CLOSE. Send the Cancel button command
                    // and wait for destruction before verifying the page events.
                    const int Cancel = 2;
                    const uint Command = 0x0111;
                    if (GetDlgItem(dialog, Cancel) == IntPtr.Zero) continue;
                    Trace.TraceInformation("Cancelling print dialog {0}", dialog);
                    for (int attempt = 0; attempt < 50; attempt++)
                    {
                        await Task.Delay(100).ConfigureAwait(false);
                        if (!ProcessDialogs().Contains(dialog)) return;
                        var button = GetDlgItem(dialog, Cancel);
                        if (button != IntPtr.Zero && !PostMessage(dialog, Command, (IntPtr)Cancel, button))
                            throw new InvalidOperationException("Cancel print dialog");
                    }
                    throw new TimeoutException("Print dialog remained open after cancellation");
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
            throw new TimeoutException("No native print dialog in the browser process");
        }

        public static async Task CancelAsync(Action print)
        {
            var existing = ProcessDialogs();
            var cancelled = Task.Run(() => CancelPrintDialogAsync(existing));
            print();
            await cancelled;
        }

        [DllImport("Backend.AppKit")]
        private static extern int WatchPrintPanel();
        [DllImport("Backend.AppKit")]
        private static extern int PrintPanelState();

        internal static async Task VerifyAsync(IWebBrowser view, List<string> results)
        {
            bool panel = OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_PRINT_PANEL") == "1";
            if (!panel && (!OperatingSystem.IsWindows() || (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" &&
                Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_PRINT_DIALOG") != "1"))) return;

            var ready = await view.EvaluateScriptAsync(
                "window.printEvents = []; onbeforeprint = () => printEvents.push(1); onafterprint = () => printEvents.push(2); true");
            if (ready.Result is not true) throw new InvalidOperationException("Install print observers");
            if (panel)
            {
                // The fixture timer also runs while AppKit is inside a nested modal loop.
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    if (WatchPrintPanel() != 1) throw new InvalidOperationException("Cannot watch AppKit print panel");
                    view.GetBrowser().GetHost().Print();
                });
                for (int i = 0; i < 200 && PrintPanelState() == 0; i++) await Task.Delay(50);
                if (PrintPanelState() != 1)
                {
                    Console.WriteLine("No confirmed AppKit print cancellation");
                    return;
                }
            }
            else await CancelAsync(view.GetBrowser().GetHost().Print);
            for (int i = 0; i < 100; i++)
            {
                if ((await view.EvaluateScriptAsync("printEvents.join()")).Result is "1,2")
                {
                    results.Add(panel ? "print.appkit" : "print.windows");
                    return;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("Expected beforeprint and afterprint after cancellation");
        }
    }
}
