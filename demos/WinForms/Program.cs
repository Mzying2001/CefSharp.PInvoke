using System;
using System.Windows.Forms;
using CefSharp.WinForms;

namespace CefSharp.PInvoke.Demos.WinForms
{
    internal static class Program
    {
        [STAThread]
        private static int Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            try
            {
                var app = new BrowserApplication();
                using (var settings = new CefSettings())
                {
                    if (!app.Initialize(settings, "WinForms")) { return 0; }
                }

                try
                {
                    using (var window = new MainForm())
                    {
                        window.Shown += (_, _) => app.WindowShown(() =>
                        {
                            if (window.IsDisposed || !window.Visible) { return; }
                            if (window.WindowState == FormWindowState.Minimized) { window.WindowState = FormWindowState.Normal; }
                            window.Activate();
                        });
                        Application.Run(window);
                    }
                }
                finally
                {
                    BrowserApplication.Shutdown();
                }

                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "CefSharp.PInvoke WinForms Demo", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
