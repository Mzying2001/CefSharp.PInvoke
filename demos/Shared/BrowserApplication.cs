using System;
using System.IO;

namespace CefSharp.PInvoke.Demos
{
    internal static class BrowserApplication
    {
        internal static void Initialize(CefSettingsBase settings, string demoName)
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CefSharp.PInvoke", "Demos", demoName);
            Directory.CreateDirectory(profile);
            settings.RootCachePath = profile;
            settings.LogFile = Path.Combine(profile, "cef.log");

            CefSharpSettings.WcfEnabled = false;
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            if (!Cef.Initialize(settings))
            {
                throw new InvalidOperationException("CEF initialization failed.");
            }
        }

        internal static void Shutdown()
        {
            try
            {
                Cef.WaitForBrowsersToClose(10000);
            }
            finally
            {
                Cef.Shutdown();
            }
        }
    }
}
