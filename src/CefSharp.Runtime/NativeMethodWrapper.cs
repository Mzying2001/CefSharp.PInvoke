using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    /// <summary>Exposes native memory and Win32 window operations used by CefSharp controls.</summary>
    public sealed class NativeMethodWrapper
    {
        /// <summary>Copies bytes between unmanaged buffers.</summary>
        /// <param name="destination">The writable destination address.</param>
        /// <param name="source">The readable source address.</param>
        /// <param name="numberOfBytes">The number of bytes to copy.</param>
        /// <remarks>Both buffers must remain valid for the requested byte count throughout the call.</remarks>
        /// <exception cref="ArgumentOutOfRangeException">The byte count is negative.</exception>
        public static unsafe void MemoryCopy(IntPtr destination, IntPtr source, int numberOfBytes)
        {
            if (numberOfBytes < 0) { throw new ArgumentOutOfRangeException(nameof(numberOfBytes)); }
            Buffer.MemoryCopy((void*)source, (void*)destination, numberOfBytes, numberOfBytes);
        }

        /// <summary>Checks whether a descendant of a window has keyboard focus on the calling thread.</summary>
        /// <param name="handle">The parent window handle.</param>
        /// <returns><see langword="true"/> if the focused window is a descendant of the specified window.</returns>
        public static bool IsFocused(IntPtr handle)
        {
#if CEF_WINDOWS
            var focused = GetFocus();
            return focused != IntPtr.Zero && IsChild(handle, focused);
#else
            throw new PlatformNotSupportedException();
#endif
        }

        /// <summary>Clears the <c>WS_EX_NOACTIVATE</c> flag so the browser window can be activated.</summary>
        /// <param name="browserHwnd">The browser window handle.</param>
        public static void RemoveExNoActivateStyle(IntPtr browserHwnd)
        {
#if CEF_WINDOWS
            const int extendedStyle = -20, noActivate = 0x08000000;
            int style = GetWindowLongW(browserHwnd, extendedStyle);
            if ((style & noActivate) != 0)
            {
                SetWindowLongW(browserHwnd, extendedStyle, style & ~noActivate);
            }
#else
            throw new PlatformNotSupportedException();
#endif
        }

#if CEF_WINDOWS
        [DllImport("user32.dll")]
        private static extern IntPtr GetFocus();
        [DllImport("user32.dll")]
        private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int GetWindowLongW(IntPtr window, int index);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int SetWindowLongW(IntPtr window, int index, int value);
#endif

        /// <summary>Changes the native parent of a child window.</summary>
        public static void SetWindowParent(IntPtr child, IntPtr newParent)
        {
#if CEF_WINDOWS
            SetParent(child, newParent);
#else
            throw new PlatformNotSupportedException();
#endif
        }

        /// <summary>Gets a shared cursor from the loaded CEF module.</summary>
        public static IntPtr LoadCursorFromLibCef(int resourceIdentifier)
        {
#if CEF_WINDOWS
            var module = GetModuleHandleW("libcef.dll");
            return module == 0 ? 0 : LoadCursorW(module, unchecked((ushort)resourceIdentifier));
#else
            throw new PlatformNotSupportedException();
#endif
        }

#if CEF_WINDOWS
        [DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string name);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr LoadCursorW(IntPtr module, IntPtr resource);
#endif

        /// <summary>Moves and resizes a window without activating it or changing its Z order.</summary>
        /// <param name="window">The window handle.</param>
        /// <param name="x">The new left coordinate in pixels.</param>
        /// <param name="y">The new top coordinate in pixels.</param>
        /// <param name="width">The new width in pixels.</param>
        /// <param name="height">The new height in pixels.</param>
        /// <exception cref="Win32Exception">Windows could not move or resize the window.</exception>
        public static void SetWindowPosition(IntPtr window, int x, int y, int width, int height)
        {
#if CEF_WINDOWS
            if (!SetWindowPos(window, IntPtr.Zero, x, y, width, height, 0x0014))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
#else
            throw new PlatformNotSupportedException();
#endif
        }

#if CEF_WINDOWS
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
#endif
    }
}
