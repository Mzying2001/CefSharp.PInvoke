using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;
#if CEF_WINDOWS
using System.ComponentModel;
#elif !CEF_MAC
using System.IO;
using System.Threading;
#endif

namespace Backend.Platform
{
    internal sealed unsafe partial class CefMainArgs : IDisposable
    {
        internal cef_main_args_t Arguments { get; }

#if CEF_WINDOWS
        internal CefMainArgs()
        {
            nint instance = GetModuleHandle(0);
            if (instance == 0)
            {
#if NET8_0_OR_GREATER
                throw new Win32Exception(Marshal.GetLastPInvokeError());
#else
                throw new Win32Exception(Marshal.GetLastWin32Error());
#endif
            }
            // On Windows CEF gets the original command line from the OS.
            Arguments = new cef_main_args_t { instance = instance };
        }

#if NET8_0_OR_GREATER
        [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", SetLastError = true)]
        private static partial nint GetModuleHandle(nint moduleName);
#else
        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", SetLastError = true)]
        private static extern nint GetModuleHandle(nint moduleName);
#endif

        public void Dispose() { }
#elif CEF_MAC
        internal CefMainArgs()
        {
            Arguments = new cef_main_args_t { argc = *GetArgc(), argv = *GetArgv() };
        }

        [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "_NSGetArgc")]
        private static partial int* GetArgc();

        [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "_NSGetArgv")]
        private static partial nint* GetArgv();

        public void Dispose() { }
#else
        private nint storage;

        internal CefMainArgs()
        {
            // Preserve the original executable and UTF-8 bytes, including empty arguments.
            byte[] commandLine = File.ReadAllBytes("/proc/self/cmdline");
            if (commandLine.Length < 2 || commandLine[0] == 0 || commandLine[^1] != 0)
            {
                throw new InvalidOperationException("The original Linux process arguments are unavailable.");
            }
            int argc = commandLine.AsSpan().Count((byte)0);
            int pointerBytes = checked((argc + 1) * sizeof(nint));
            storage = (nint)NativeMemory.Alloc((nuint)checked(pointerBytes + commandLine.Length));
            nint* argv = (nint*)storage;
            byte* text = (byte*)storage + pointerBytes;
            commandLine.CopyTo(new Span<byte>(text, commandLine.Length));
            argv[0] = (nint)text;
            int argument = 1;
            for (int offset = 0; offset < commandLine.Length - 1; offset++)
            {
                if (text[offset] == 0)
                {
                    argv[argument++] = (nint)(text + offset + 1);
                }
            }
            argv[argc] = 0;
            Arguments = new cef_main_args_t { argc = argc, argv = storage };
        }

        public void Dispose() => NativeMemory.Free((void*)Interlocked.Exchange(ref storage, 0));
#endif
    }
}
