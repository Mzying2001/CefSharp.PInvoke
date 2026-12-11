using Backend.Cef;
using Backend.Cef.Interop;
using System;

namespace Backend.Platform
{
    internal static class CefProcess
    {
        internal const int BrowserProcess = -1;
        internal static string InstallationRoot => AppContext.BaseDirectory;

        internal static unsafe int ExecuteProcess()
        {
            CefLibrary.Load(InstallationRoot);
            using var startup = new CefMainArgs();
            var args = startup.Arguments;
            nint mainArgs = (nint)(&args);
            using var app = NeedsRendererHandler() ? CefApplication.CreateForRenderer() : null;
            return app == null ? NativeMethods.cef_execute_process(mainArgs, 0, 0) : app.Use(pointer =>
            {
                CefReference.AddRef(pointer);
                return NativeMethods.cef_execute_process(mainArgs, pointer, 0);
            });
        }

        private static bool NeedsRendererHandler()
        {
            foreach (string argument in Environment.GetCommandLineArgs())
            {
                if (argument == "--") { break; }
                if (argument == "--type=renderer") { return true; }
#if !CEF_WINDOWS
                // CEF can run the renderer in a child forked from the zygote with the same cef_app_t.
                if (argument == "--type=zygote") { return true; }
#endif
            }
            return false;
        }
    }
}
