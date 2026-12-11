using CefSharp.Structs;
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CefSharp.Core
{
    public sealed class WindowInfo : IWindowInfo
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public uint Style { get; set; }
        public uint ExStyle { get; set; }
        public IntPtr ParentWindowHandle { get; set; }
        public IntPtr WindowHandle { get; set; }
        public string WindowName { get; set; } = string.Empty;
        public bool WindowlessRenderingEnabled { get; set; }
        public bool SharedTextureEnabled { get; set; }
        public bool ExternalBeginFrameEnabled { get; set; }
        public CefRuntimeStyle RuntimeStyle { get; set; }

        public void SetAsChild(IntPtr parentHandle)
        {
            if (!GetClientRect(parentHandle, out var rect)) { throw new Win32Exception(Marshal.GetLastWin32Error()); }
            SetAsChild(parentHandle, rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        public void SetAsChild(IntPtr parentHandle, Rect bounds) =>
            SetAsChild(parentHandle, bounds.X, bounds.Y, checked(bounds.X + bounds.Width), checked(bounds.Y + bounds.Height));

        public void SetAsChild(IntPtr parentHandle, int left, int top, int right, int bottom)
        {
            const uint childVisibleClipped = 0x56000000;
            ParentWindowHandle = parentHandle;
            Style = childVisibleClipped;
            WindowlessRenderingEnabled = false;
            X = left;
            Y = top;
            Width = checked(right - left);
            Height = checked(bottom - top);
        }

        public void SetAsPopup(IntPtr parentHandle, string windowName) =>
            throw new NotSupportedException("The Windows Runtime supports child HWNDs and windowless browsers.");

        public void SetAsWindowless(IntPtr parentHandle)
        {
            ParentWindowHandle = parentHandle;
            WindowlessRenderingEnabled = true;
        }

        public IWindowInfo UnWrap() => this;
        public void Dispose() { }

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
    }
}
