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

        public static bool IsFocused(IntPtr handle)
        {
            var focused = GetFocus();
            return focused != IntPtr.Zero && IsChild(handle, focused);
        }

        public static void RemoveExNoActivateStyle(IntPtr browserHwnd)
        {
            const int extendedStyle = -20, noActivate = 0x08000000;
            int style = GetWindowLongW(browserHwnd, extendedStyle);
            if ((style & noActivate) != 0)
            {
                SetWindowLongW(browserHwnd, extendedStyle, style & ~noActivate);
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetFocus();
        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int GetWindowLongW(IntPtr window, int index);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int SetWindowLongW(IntPtr window, int index, int value);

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
