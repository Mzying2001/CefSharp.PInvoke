using CefSharp.WinForms;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CefSharp.PInvoke.Switch
{
    internal static partial class Program
    {
        private static CefSettingsBase CreateSettings() => new CefSettings();

        private static void RunHost()
        {
            using var form = new Form { ClientSize = new Size(400, 300), AutoScaleMode = AutoScaleMode.None };
            Exception failure = null;
            form.Shown += async (sender, args) =>
            {
                try
                {
                    var handler = new PageHandler();
                    using var browser = new ChromiumWebBrowser(Page) { Dock = DockStyle.Fill, RequestHandler = handler };
                    var loaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    browser.FrameLoadEnd += (s, e) =>
                    {
                        if (e.Frame.IsMain && e.Url == Page) { loaded.TrySetResult(e.HttpStatusCode); }
                    };
                    form.Controls.Add(browser);
                    Require(await loaded.Task == 200, "Main frame status");
                    var child = browser.GetBrowser().GetHost().GetWindowHandle();
                    Require(child != IntPtr.Zero && GetParent(child) == browser.Handle, "Browser HWND");
                    await CheckSizeAsync(child, form.ClientSize);
                    form.ClientSize = View;
                    await CheckSizeAsync(child, View);
                    Events.Add("childResized");
                    await CheckBrowserAsync(browser, handler);
                }
                catch (Exception error) { failure = error; }
                finally { form.Close(); }
            };
            Application.Run(form);
            if (failure != null) { throw new InvalidOperationException("WinForms fixture failed", failure); }
        }

        private static async Task CheckSizeAsync(IntPtr child, Size size)
        {
            for (int i = 0; i < 100; i++)
            {
                if (GetClientRect(child, out var bounds) && bounds.Size == size) { return; }
                await Task.Delay(50);
            }
            throw new TimeoutException("Browser HWND size " + size);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr child);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr child, out Rectangle bounds);
    }
}
