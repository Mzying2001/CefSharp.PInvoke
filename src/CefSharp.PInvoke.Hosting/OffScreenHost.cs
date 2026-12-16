using System;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.Hosting
{
    /// <summary>Runs a windowless CEF application on the process main thread.</summary>
    public static class OffScreenHost
    {
        /// <summary>Initializes CEF, runs the asynchronous application and shuts down on the calling thread.</summary>
        /// <param name="settings">The CefSharp settings. On Linux set ozone-platform to headless for a display-free run.</param>
        /// <param name="application">Invoked on a worker after the CEF context is ready.</param>
        /// <returns>Zero on success or the original CEF exit code on early exit.</returns>
        public static int Run(CefSettingsBase settings, Func<Task> application)
        {
            ArgumentNullException.ThrowIfNull(settings);
            ArgumentNullException.ThrowIfNull(application);
            return Core.Cef.RunHost(() =>
            {
                settings.WindowlessRenderingEnabled = true;
                settings.MultiThreadedMessageLoop = !OperatingSystem.IsMacOS();
                settings.ExternalMessagePump = OperatingSystem.IsMacOS();
                if (OperatingSystem.IsLinux() && !settings.CefCommandLineArgs.ContainsKey("ozone-platform"))
                {
                    settings.CefCommandLineArgs.Add("ozone-platform",
                        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ? "headless" : "x11");
                }
                CefSharpSettings.ShutdownOnExit = false;
                return Cef.Initialize(settings);
            }, application, Cef.Shutdown);
        }
    }
}
