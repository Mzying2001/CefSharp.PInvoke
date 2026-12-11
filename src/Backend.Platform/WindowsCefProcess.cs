using Backend.Cef.Interop;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Backend.Platform
{
    internal static partial class WindowsCefProcess
    {
        internal const int BrowserProcess = -1;
        internal static string InstallationRoot => AppContext.BaseDirectory;

        internal static unsafe int ExecuteProcess()
        {
            CefLibrary.Load(InstallationRoot);
            var args = GetMainArgs();
            // On Windows CEF reads the original command line from the OS.
            return NativeMethods.cef_execute_process((nint)(&args), 0, 0);
        }

        internal static cef_main_args_t GetMainArgs()
        {
            nint instance = GetModuleHandle(0);
            return instance != 0 ? new cef_main_args_t { instance = instance } :
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", SetLastError = true)]
        private static partial nint GetModuleHandle(nint moduleName);
    }
}
