using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    public static class NativeMethodWrapper
    {
        public static unsafe void MemoryCopy(IntPtr destination, IntPtr source, int numberOfBytes)
        {
            if (numberOfBytes < 0) { throw new ArgumentOutOfRangeException(nameof(numberOfBytes)); }
            Buffer.MemoryCopy((void*)source, (void*)destination, numberOfBytes, numberOfBytes);
        }

        public static void SetWindowPosition(IntPtr window, int x, int y, int width, int height)
        {
            if (!SetWindowPos(window, IntPtr.Zero, x, y, width, height, 0x0014))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    }
}
