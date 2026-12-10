using Backend.Cef.Interop;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Cef
{
    internal sealed class CefPaintFrame
    {
        internal CefPaintFrame(int width, int height, bool popup, cef_rect_t[] dirtyRects, byte[] pixels)
        {
            Width = width;
            Height = height;
            Popup = popup;
            DirtyRects = dirtyRects;
            Pixels = pixels;
        }

        internal int Width { get; }
        internal int Height { get; }
        internal bool Popup { get; }
        internal cef_rect_t[] DirtyRects { get; }
        internal byte[] Pixels { get; }
    }

    internal static unsafe class CefClient
    {
        private sealed class Handlers : IDisposable
        {
            internal nint LifeSpan;
            internal nint Render;

            public void Dispose()
            {
                if (Render != 0)
                {
                    CefReference.Release(Render);
                }
                if (LifeSpan != 0)
                {
                    CefReference.Release(LifeSpan);
                }
            }
        }

        private sealed class BrowserEvents
        {
            internal readonly Action<nint> Opened;
            internal readonly Action<nint> Closed;

            internal BrowserEvents(Action<nint> opened, Action<nint> closed)
            {
                Opened = opened;
                Closed = closed;
            }
        }

        private sealed class Paint
        {
            internal readonly cef_rect_t Bounds;
            internal readonly Action<CefPaintFrame> Deliver;

            internal Paint(cef_rect_t bounds, Action<CefPaintFrame> deliver)
            {
                Bounds = bounds;
                Deliver = deliver;
            }
        }

        internal static CefReference Create(Action<nint> opened, Action<nint> closed, int width, int height,
            Action<CefPaintFrame>? paint = null)
        {
            if (paint != null && (width <= 0 || height <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(width), "CEF view dimensions must be positive.");
            }

            var handlers = new Handlers();
            try
            {
                handlers.LifeSpan = CefCallbackObject.Create<cef_life_span_handler_t>(new BrowserEvents(opened, closed));
                var life = (cef_life_span_handler_t*)handlers.LifeSpan;
                life->on_after_created = AfterCreatedAddress;
                life->on_before_close = BeforeCloseAddress;
                if (paint != null)
                {
                    var bounds = new cef_rect_t { width = width, height = height };
                    handlers.Render = CefCallbackObject.Create<cef_render_handler_t>(new Paint(bounds, paint));
                    var render = (cef_render_handler_t*)handlers.Render;
                    render->get_view_rect = GetViewRectAddress;
                    render->on_paint = OnPaintAddress;
                }

                nint pointer = CefCallbackObject.Create<cef_client_t>(handlers);
                var client = (cef_client_t*)pointer;
                client->get_life_span_handler = GetLifeSpanAddress;
                client->get_render_handler = GetRenderAddress;
                return CefReference.Take(pointer);
            }
            catch
            {
                handlers.Dispose();
                throw;
            }
        }

        private static nint ReturnHandler(nint handler)
        {
            if (handler != 0)
            {
                CefReference.AddRef(handler);
            }
            return handler;
        }

        private static nint GetLifeSpan(nint self) => CefCallbackObject.Invoke<Handlers, nint>(
            self, "get_life_span_handler", 0, handlers => ReturnHandler(handlers.LifeSpan), 0);

        private static nint GetRender(nint self) => CefCallbackObject.Invoke<Handlers, nint>(
            self, "get_render_handler", 0, handlers => ReturnHandler(handlers.Render), 0);

        private static void BrowserEvent(nint self, nint browser, bool opened)
        {
            // CEF refptr_diff parameters transfer a reference into the callback.
            try
            {
                CefCallbackObject.Invoke<BrowserEvents, int>(self,
                    opened ? "on_after_created" : "on_before_close", browser, events =>
                    {
                        (opened ? events.Opened : events.Closed)(browser);
                        return 0;
                    }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        private static void GetViewRect(nint self, nint browser, nint rectangle)
        {
            try
            {
                *(cef_rect_t*)rectangle = CefCallbackObject.Invoke<Paint, cef_rect_t>(
                    self, "get_view_rect", browser, state => state.Bounds, new cef_rect_t { width = 1, height = 1 });
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        private static void OnPaint(nint self, nint browser, cef_paint_element_type_t type,
            nuint count, nint rectangles, nint pixels, int width, int height)
        {
            try
            {
                CefCallbackObject.Invoke<Paint, int>(self, "on_paint", browser, state =>
                {
                    if (width <= 0 || height <= 0 || pixels == 0 || (count != 0 && rectangles == 0))
                    {
                        throw new ArgumentException("Invalid CEF paint buffer.");
                    }
                    byte[] copy = new byte[checked(width * height * 4)];
                    var dirty = new cef_rect_t[checked((int)count)];
                    Marshal.Copy(pixels, copy, 0, copy.Length);
                    for (int index = 0; index < dirty.Length; index++)
                    {
                        dirty[index] = ((cef_rect_t*)rectangles)[index];
                    }
                    state.Deliver(new CefPaintFrame(width, height, type == cef_paint_element_type_t.PET_POPUP, dirty, copy));
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

#if NET8_0_OR_GREATER
#if CEF_WINDOWS
        private static nint GetLifeSpanAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetLifeSpanEntry;
        private static nint GetRenderAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetRenderEntry;
        private static nint AfterCreatedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&AfterCreatedEntry;
        private static nint BeforeCloseAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&BeforeCloseEntry;
        private static nint GetViewRectAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&GetViewRectEntry;
        private static nint OnPaintAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, cef_paint_element_type_t, nuint, nint, nint, int, int, void>)&OnPaintEntry;
#else
        private static nint GetLifeSpanAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetLifeSpanEntry;
        private static nint GetRenderAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetRenderEntry;
        private static nint AfterCreatedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&AfterCreatedEntry;
        private static nint BeforeCloseAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&BeforeCloseEntry;
        private static nint GetViewRectAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&GetViewRectEntry;
        private static nint OnPaintAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, cef_paint_element_type_t, nuint, nint, nint, int, int, void>)&OnPaintEntry;
#endif
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetLifeSpanEntry(nint self) => GetLifeSpan(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetRenderEntry(nint self) => GetRender(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void AfterCreatedEntry(nint self, nint browser) => BrowserEvent(self, browser, true);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void BeforeCloseEntry(nint self, nint browser) => BrowserEvent(self, browser, false);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void GetViewRectEntry(nint self, nint browser, nint rect) => GetViewRect(self, browser, rect);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnPaintEntry(nint self, nint browser, cef_paint_element_type_t type, nuint count,
            nint rectangles, nint pixels, int width, int height) =>
            OnPaint(self, browser, type, count, rectangles, pixels, width, height);
#else
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint HandlerGetter(nint self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void BrowserCallback(nint self, nint browser);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ViewCallback(nint self, nint browser, nint rect);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void PaintCallback(nint self, nint browser, cef_paint_element_type_t type, nuint count,
            nint rectangles, nint pixels, int width, int height);

        private static readonly HandlerGetter LifeSpanEntry = GetLifeSpan;
        private static readonly HandlerGetter RenderEntry = GetRender;
        private static readonly BrowserCallback OpenEntry = (self, browser) => BrowserEvent(self, browser, true);
        private static readonly BrowserCallback CloseEntry = (self, browser) => BrowserEvent(self, browser, false);
        private static readonly ViewCallback RectEntry = GetViewRect;
        private static readonly PaintCallback PaintEntry = OnPaint;
        private static readonly nint GetLifeSpanAddress = Marshal.GetFunctionPointerForDelegate(LifeSpanEntry);
        private static readonly nint GetRenderAddress = Marshal.GetFunctionPointerForDelegate(RenderEntry);
        private static readonly nint AfterCreatedAddress = Marshal.GetFunctionPointerForDelegate(OpenEntry);
        private static readonly nint BeforeCloseAddress = Marshal.GetFunctionPointerForDelegate(CloseEntry);
        private static readonly nint GetViewRectAddress = Marshal.GetFunctionPointerForDelegate(RectEntry);
        private static readonly nint OnPaintAddress = Marshal.GetFunctionPointerForDelegate(PaintEntry);
#endif
    }
}
