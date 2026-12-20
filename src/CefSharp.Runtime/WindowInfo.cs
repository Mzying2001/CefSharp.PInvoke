using CefSharp.Structs;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    /// <summary>Describes the Windows child window or windowless configuration used to create a CEF browser.</summary>
    public class WindowInfo : IWindowInfo
    {
        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~WindowInfo() => Dispose(false);

        /// <summary>Gets or sets the left coordinate of the browser bounds in pixels.</summary>
        public virtual int X { get; set; }

        /// <summary>Gets or sets the top coordinate of the browser bounds in pixels.</summary>
        public virtual int Y { get; set; }

        /// <summary>Gets or sets the width of the browser bounds in pixels.</summary>
        public virtual int Width { get; set; }

        /// <summary>Gets or sets the height of the browser bounds in pixels.</summary>
        public virtual int Height { get; set; }

        /// <summary>Gets or sets the Win32 window style flags.</summary>
        public virtual uint Style { get; set; }

        /// <summary>Gets or sets the extended Win32 window style flags.</summary>
        public virtual uint ExStyle { get; set; }

        /// <summary>Gets or sets the native parent window handle.</summary>
        public virtual IntPtr ParentWindowHandle { get; set; }

        /// <summary>Gets or sets the window handle stored for CefSharp compatibility.</summary>
        public virtual IntPtr WindowHandle { get; set; }

        /// <summary>Gets or sets the window title stored for CefSharp compatibility.</summary>
        public virtual string WindowName { get; set; } = string.Empty;

        /// <summary>Gets or sets whether to request a browser without a native child window.</summary>
        public virtual bool WindowlessRenderingEnabled { get; set; }

        /// <summary>Gets or sets the request for shared texture rendering on Windows.</summary>
        public virtual bool SharedTextureEnabled { get; set; }

        /// <summary>Gets or sets the request for externally driven frames on windowless browsers.</summary>
        public virtual bool ExternalBeginFrameEnabled { get; set; }

        /// <summary>Gets or sets the CEF runtime style used to create the browser.</summary>
        public virtual CefRuntimeStyle RuntimeStyle { get; set; }

        /// <summary>Configures a child browser to fill the parent window's client area.</summary>
        /// <param name="parentHandle">The handle of the parent window.</param>
        /// <exception cref="Win32Exception">The parent window's client area could not be read.</exception>
        public virtual void SetAsChild(IntPtr parentHandle)
        {
#if CEF_WINDOWS
            if (!GetClientRect(parentHandle, out var rect)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            SetAsChild(parentHandle, rect.Left, rect.Top, rect.Right, rect.Bottom);
#else
            throw new PlatformNotSupportedException();
#endif
        }

        /// <summary>Configures a child browser with the given bounds.</summary>
        /// <param name="parentHandle">The handle of the parent window.</param>
        /// <param name="bounds">The bounds in the parent's client coordinates, in pixels.</param>
        public virtual void SetAsChild(IntPtr parentHandle, Rect bounds) =>
            SetAsChild(parentHandle, bounds.X, bounds.Y, checked(bounds.X + bounds.Width), checked(bounds.Y + bounds.Height));

        /// <summary>Configures a child browser using the four edges of its bounds.</summary>
        /// <param name="parentHandle">The handle of the parent window.</param>
        /// <param name="left">The left edge in parent client pixels.</param>
        /// <param name="top">The top edge in parent client pixels.</param>
        /// <param name="right">The right edge in parent client pixels.</param>
        /// <param name="bottom">The bottom edge in parent client pixels.</param>
        public virtual void SetAsChild(IntPtr parentHandle, int left, int top, int right, int bottom)
        {
            if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException(); }
            const uint childVisibleClipped = 0x56010000; // WS_CHILD | WS_VISIBLE | WS_CLIP* | WS_TABSTOP
            ParentWindowHandle = parentHandle;
            Style = childVisibleClipped;
            WindowlessRenderingEnabled = false;
            X = left;
            Y = top;
            Width = checked(right - left);
            Height = checked(bottom - top);
        }

        /// <summary>Requests a native popup window through the CefSharp compatibility interface.</summary>
        /// <param name="parentHandle">The requested parent window handle.</param>
        /// <param name="windowName">The requested popup title.</param>
        public virtual void SetAsPopup(IntPtr parentHandle, string windowName)
        {
            if (!OperatingSystem.IsWindows()) { throw new PlatformNotSupportedException(); }
            Style = 0x16cf0000; // Visible overlapped window with child and sibling clipping.
            ParentWindowHandle = parentHandle;
            WindowName = windowName;
            X = Y = Width = Height = int.MinValue; // CW_USEDEFAULT
        }

        /// <summary>Configures the browser for windowless rendering.</summary>
        /// <param name="parentHandle">The native parent window handle supplied to CEF.</param>
        public virtual void SetAsWindowless(IntPtr parentHandle)
        {
            ParentWindowHandle = parentHandle;
            WindowlessRenderingEnabled = true;
        }

        /// <summary>Returns the underlying window configuration.</summary>
        /// <returns>This instance.</returns>
        public virtual IWindowInfo UnWrap() => this;

        /// <summary>Implements the CefSharp disposal contract. This configuration owns no native window.</summary>
        public void Dispose()
        {
            Dispose(true);
            System.GC.SuppressFinalize(this);
        }

        /// <summary>Releases resources held by this wrapper.</summary>
        /// <param name="disposing">Whether disposal was explicitly requested.</param>
        protected virtual void Dispose(bool disposing) { }

#if CEF_WINDOWS
        [StructLayout(LayoutKind.Sequential)]
        private struct WinRect
        {
            internal int Left;
            internal int Top;
            internal int Right;
            internal int Bottom;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr window, out WinRect rectangle);
#endif
    }
}
