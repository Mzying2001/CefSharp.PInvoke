using Backend.Cef;
using Backend.Cef.Interop;
using System;

namespace Backend.Platform
{
    internal static class CefProcess
    {
        internal const int BrowserProcess = -1;
        internal static string InstallationRoot => OperatingSystem.IsMacOS() ? MacFrameworkRoot(false) : AppContext.BaseDirectory;

        private static string MacFrameworkRoot(bool helper) => CefLibrary.MacFrameworkRoot(
            Environment.ProcessPath ?? throw new InvalidOperationException("The CEF apphost executable path is unavailable."), helper);

        internal static unsafe int ExecuteProcess(bool helper = false, string? installation = null,
            Action? initialized = null, Action<nint, nint, nint, bool>? contextChanged = null)
        {
            bool mac = OperatingSystem.IsMacOS();
            // macOS launches child roles through their Helper.app bundles.
            if (mac && !helper)
            {
                return BrowserProcess;
            }
            using var startup = new CefMainArgs();
            var args = startup.Arguments;
            string root = mac ? MacFrameworkRoot(true) : installation ?? InstallationRoot;
#if CEF_MAC
            using var sandbox = Array.IndexOf(Environment.GetCommandLineArgs(), "--no-sandbox") < 0 &&
                Array.Exists(Environment.GetCommandLineArgs(), value => value.StartsWith("--type=", StringComparison.Ordinal))
                ? MacHelperSandbox.Initialize(root, args) : null;
#endif
            CefLibrary.Load(root);
            nint mainArgs = (nint)(&args);
            string[] arguments = Environment.GetCommandLineArgs();
#if CEF_WINDOWS
            nint info = WindowsSandbox.GetInfo();
#else
            const int info = 0;
#endif
            bool renderer = NeedsRendererHandler(arguments);
            var schemes = CefCustomSchemes.FromChildArguments(arguments);
            using var app = renderer || schemes != null ? CefApplication.CreateForChild(renderer, schemes, initialized, contextChanged) : null;
            return app == null ? NativeMethods.cef_execute_process(mainArgs, 0, info) : app.Use(pointer =>
            {
                CefReference.AddRef(pointer);
                return NativeMethods.cef_execute_process(mainArgs, pointer, info);
            });
        }

        private static bool NeedsRendererHandler(string[] arguments)
        {
            foreach (string argument in arguments)
            {
                if (argument == "--") { break; }
                if (argument == "--type=renderer") { return true; }
#if !CEF_WINDOWS && !CEF_MAC
                // CEF can run the renderer in a child forked from the zygote with the same cef_app_t.
                if (argument == "--type=zygote") { return true; }
#endif
            }
            return false;
        }
    }
}
