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
                using (var settings = new CefSettings())
                {
                    BrowserApplication.Initialize(settings, "WinForms");
                }

                try
                {
                    using (var window = new MainForm())
                    {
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
