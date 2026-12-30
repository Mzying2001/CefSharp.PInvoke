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
            internal readonly string Key = Guid.NewGuid().ToString("N");
            internal IDragData? Source;
            internal byte[]? Preview;
            internal Exception? Failure;
            internal int Count;

            public bool OnDragEnter(IWebBrowser view, IBrowser browser, IDragData data, DragOperationsMask mask)
            {
                if (view == owner && Cef.CurrentlyOnThread(CefThreadIds.TID_UI) &&
                    browser.Identifier == owner.GetBrowser().Identifier && mask == DragOperationsMask.Copy &&
                    data.FragmentText == Key && Source != null)
                {
                    Count++;
                    try { Preview = SharedOffScreen.ImageDrag.Inspect(Source); }
                    catch (Exception error) { Failure = error; }
                }
                return true;
            }

            public void OnDraggableRegionsChanged(IWebBrowser view, IBrowser browser, IFrame frame, IList<DraggableRegion> regions) { }
        }

        private static async Task VerifyNativeDragAsync(CefSharp.WinForms.ChromiumWebBrowser view, string url)
        {
            var point = view.PointToScreen(new System.Drawing.Point(20, 20));
            long location = ((long)point.Y << 32) | (uint)point.X;
            var previous = view.DragHandler;
            var probe = new NativeDrag(view);
            view.DragHandler = probe;
            try
            {
                // OLE transports a key. Keep the CEF source alive only during this in-process drag.
                await SharedOffScreen.ImageDrag.TransferAsync(url, source =>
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
                        data.SetText(probe.Key);
                        probe.Source = source;
                        int effect = 1;
                        target.DragEnter(data, 1, location, ref effect);
                        target.DragLeave();
                        if (probe.Failure != null) throw new InvalidOperationException("Native image transfer", probe.Failure);
                        Require(probe.Count == 1, "Native browser drag enter");
                    }
                    finally
                    {
                        probe.Source = null;
                        Marshal.ReleaseComObject(target);
                    }
                });
                var preview = Convert.ToBase64String(probe.Preview ?? throw new InvalidOperationException("No preview"));
                var rendered = await view.EvaluateScriptAsPromiseAsync($"""
                    const image = new Image();
                    image.src = 'data:image/png;base64,{preview}';
                    await image.decode();
                    const canvas = document.createElement('canvas');
                    const context = canvas.getContext('2d');
                    context.drawImage(image,0,0);
                    return image.width > 0 && image.height > 0 && context.getImageData(0,0,image.width,image.height).data.some(v=>v>0);
                    """, TimeSpan.FromSeconds(8));
                Require(rendered.Result is true, "WinForms drag preview");
            }
            finally { view.DragHandler = previous; }
        }
    }
}
