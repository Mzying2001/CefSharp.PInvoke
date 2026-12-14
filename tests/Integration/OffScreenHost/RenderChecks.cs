using CefSharp;
using CefSharp.OffScreen;
using CefSharp.Structs;
using System;
using System.Linq;

namespace OffScreenHost
{
    internal static class RenderChecks
    {
        internal static unsafe void Run()
        {
            using var handler = new DefaultRenderHandler(null);
            byte[] source = [1, 2, 3, 255, 9, 10, 11, 255];
            var main = handler.BitmapBuffer;
            var dirty = new Rect(1, 0, 1, 1);
            fixed (byte* pointer = source)
            {
                var address = (IntPtr)pointer;
                handler.OnPaint(PaintElementType.View, dirty, address, 2, 1);
                source[0] = 90;
                if (main.Buffer[0] != 1 || main.NumberOfBytes != 8 || !main.DirtyRect.Equals(dirty))
                {
                    throw new InvalidOperationException("The view did not retain its own BGRA frame and dirty rectangle.");
                }
                Reject<OverflowException>(() => main.UpdateBuffer(int.MaxValue, 1, address, dirty));
                Reject<OverflowException>(() => main.UpdateBuffer(2, int.MaxValue, address, dirty));
                Reject<ArgumentOutOfRangeException>(() => main.UpdateBuffer(1, 1, address, dirty));
                Reject<ArgumentOutOfRangeException>(() => main.UpdateBuffer(0, 1, address, dirty));
                Reject<ArgumentNullException>(() => main.UpdateBuffer(2, 1, IntPtr.Zero, dirty));
                handler.OnPopupSize(dirty);
                handler.OnPopupShow(true);
                handler.OnPaint(PaintElementType.Popup, new Rect(0, 0, 1, 1), address, 1, 1);
                Array.Clear(source);
            }
            lock (handler.BitmapLock)
            {
                if (!handler.PopupOpen || handler.PopupSize.Width != 1 || handler.PopupSize.Height != 1)
                {
                    throw new InvalidOperationException("Invalid popup bounds.");
                }
                var composite = main.Buffer.ToArray();
                var point = handler.PopupPosition;
                handler.PopupBuffer.Buffer.CopyTo(composite, (point.Y * main.Width + point.X) * 4);
                if (!composite.SequenceEqual(new byte[] { 1, 2, 3, 255, 90, 2, 3, 255 }) || main.Buffer[4] != 9)
                {
                    throw new InvalidOperationException("Popup pixels and main view must remain independently composable.");
                }
            }
            handler.OnPopupShow(false);
            if (handler.PopupOpen) { throw new InvalidOperationException("Popup remained visible."); }
            Console.WriteLine("BGRA copy, dirty bounds, overflow and popup composition passed.");
        }

        private static void Reject<T>(Action operation) where T : Exception
        {
            try { operation(); }
            catch (T) { return; }
            throw new InvalidOperationException($"Expected {typeof(T).Name}.");
        }
    }
}
