using CefSharp;
using CefSharp.Enums;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDropTarget
        {
            void DragEnter([MarshalAs(UnmanagedType.Interface)] System.Runtime.InteropServices.ComTypes.IDataObject data, int keys, long point, ref int effect);
            void DragOver(int keys, long point, ref int effect);
            void DragLeave();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetProp(IntPtr window, string name);

        private delegate bool WindowCallback(IntPtr window, IntPtr state);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr state);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        private sealed class NativeDrag(IWebBrowser owner) : IDragHandler
        {
            internal int Count;

            public bool OnDragEnter(IWebBrowser view, IBrowser browser, IDragData data, DragOperationsMask mask)
            {
                if (view == owner && Cef.CurrentlyOnThread(CefThreadIds.TID_UI) &&
                    browser.Identifier == owner.GetBrowser().Identifier && mask == DragOperationsMask.Copy &&
                    data.FragmentText == "probe") Count++;
                return true;
            }

            public void OnDraggableRegionsChanged(IWebBrowser view, IBrowser browser, IFrame frame, IList<DraggableRegion> regions) { }
        }

        private static async Task VerifyNativeDragAsync(CefSharp.WinForms.ChromiumWebBrowser view)
        {
            var point = view.PointToScreen(new System.Drawing.Point(20, 20));
            long location = ((long)point.Y << 32) | (uint)point.X;
            var previous = view.DragHandler;
            var probe = new NativeDrag(view);
            view.DragHandler = probe;
            try
            {
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    // Borrow only the browser's in-process OLE target on its owning STA.
                    var child = view.GetBrowser().GetHost().GetWindowHandle();
                    IntPtr pointer = IntPtr.Zero;
                    EnumChildWindows(child, (window, _) =>
                    {
                        if (GetWindowThreadProcessId(window, out uint process) == GetCurrentThreadId() &&
                            process == Environment.ProcessId) pointer = GetProp(window, "OleDropTargetInterface");
                        return pointer == IntPtr.Zero;
                    }, IntPtr.Zero);
                    Require(pointer != IntPtr.Zero, "Native browser drop target");
                    var target = (IDropTarget)Marshal.GetUniqueObjectForIUnknown(pointer);
                    try
                    {
                        var data = new Forms.DataObject();
                        data.SetText("probe");
                        int effect = 1;
                        target.DragEnter(data, 1, location, ref effect);
                        target.DragLeave();
                        Require(probe.Count == 1, "Native browser drag enter");
                    }
                    finally { Marshal.ReleaseComObject(target); }
                }).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { view.DragHandler = previous; }
        }
    }
}
