#if CEF_WINDOWS
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Backend.Platform
{
    internal static class WindowsSandbox
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern nint GetModuleHandle(string name);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern nint GetProcAddress(nint module, string name);

        internal static unsafe nint GetInfo()
        {
            string executable = System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName!;
            nint module = GetModuleHandle(Path.ChangeExtension(executable, ".dll"));
            nint export = module == 0 ? 0 : GetProcAddress(module, "GetCefSandboxInfo");
            if (export != 0)
            {
                nint info = ((delegate* unmanaged[Cdecl]<nint>)export)();
                if (info != 0) { return info; }
                throw new InvalidOperationException($"Missing CEF sandbox information for '{executable}'.");
            }
            if (File.Exists(executable + ".cef") || executable.EndsWith(".managed.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Launch the CEF bootstrap for '{executable}'.");
            }
            return 0;
        }
    }
}
#endif
