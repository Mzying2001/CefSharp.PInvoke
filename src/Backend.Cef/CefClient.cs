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
        internal CefPaintFrame(int browserId, int width, int height, int stride, bool popup, cef_rect_t[] dirtyRects, byte[] pixels)
        {
            BrowserId = browserId;
            Width = width;
            Height = height;
            Stride = stride;
            Popup = popup;
            DirtyRects = dirtyRects;
            Pixels = pixels;
        }

        internal int BrowserId { get; }
        internal int Width { get; }
        internal int Height { get; }
        internal int Stride { get; }
        internal bool Popup { get; }
        internal cef_rect_t[] DirtyRects { get; }
        internal byte[] Pixels { get; }
    }

    // The native BGRA pointer is valid only for the duration of this synchronous callback.
    internal delegate void CefBorrowedPaint(int browserId, bool popup, cef_rect_t[] dirty, nint pixels, int width, int height);
    internal delegate bool CefMessageHandler(nint browser, nint frame, cef_process_id_t source, nint message);
    internal delegate bool CefCursorChange(nint browser, nint cursor, int type, nint info);
    internal delegate bool CefScreenPoint(int x, int y, out int screenX, out int screenY);

    internal readonly struct CefViewport(cef_rect_t bounds, float scale)
    {
        internal cef_rect_t Bounds { get; } = bounds;
        internal float Scale { get; } = scale;
    }

    internal readonly struct CefPopupChange
    {
        internal CefPopupChange(int browserId, bool? visible, cef_rect_t? bounds)
        {
            BrowserId = browserId;
            Visible = visible;
            Bounds = bounds;
        }

        internal int BrowserId { get; }
        internal bool? Visible { get; }
        internal cef_rect_t? Bounds { get; }
    }

    internal static unsafe partial class CefClient
    {
        private sealed class Handlers : IDisposable
        {
            internal nint LifeSpan;
            internal nint Render;
            internal nint Load;
            internal nint Frame;
            internal nint Request;
#if CEF_WINDOWS
            internal nint Display;
#endif
            internal nint Download;
            internal CefMessageHandler? Message;

            public void Dispose()
            {
#if CEF_WINDOWS
                if (Display != 0) { CefReference.Release(Display); }
#endif
                if (Download != 0) { CefReference.Release(Download); }
                if (Request != 0)
                {
                    CefReference.Release(Request);
                }
                if (Frame != 0)
                {
                    CefReference.Release(Frame);
                }
                if (Load != 0)
                {
                    CefReference.Release(Load);
                }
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
            internal readonly Func<int, bool>? Closing;

            internal BrowserEvents(Action<nint> opened, Action<nint> closed, Func<int, bool>? closing)
            {
                Opened = opened;
                Closed = closed;
                Closing = closing;
            }
        }

        private sealed class Paint
        {
            internal readonly cef_rect_t Bounds;
            internal readonly Action<CefPaintFrame>? Deliver;
            internal readonly CefBorrowedPaint? Borrowed;
            internal readonly float? ScaleFactor;
            internal readonly Action<CefPopupChange>? Popup;
            internal readonly Func<CefViewport>? Viewport;
            internal readonly CefScreenPoint? ScreenPoint;
            internal readonly Action<int, int, int, cef_rect_t[]>? ImeRangeChanged;

            internal Paint(cef_rect_t bounds, Action<CefPaintFrame>? deliver, CefBorrowedPaint? borrowed, float? scaleFactor, Action<CefPopupChange>? popup,
                Func<CefViewport>? viewport, CefScreenPoint? screenPoint, Action<int, int, int, cef_rect_t[]>? imeRangeChanged)
            {
                Bounds = bounds;
                Deliver = deliver;
                Borrowed = borrowed;
                ScaleFactor = scaleFactor;
                Popup = popup;
                Viewport = viewport;
                ScreenPoint = screenPoint;
                ImeRangeChanged = imeRangeChanged;
            }
        }

        internal static CefReference Create(Action<nint> opened, Action<nint> closed, int width, int height,
            Action<CefPaintFrame>? paint = null, float? scaleFactor = null, Action<CefNavigation>? navigation = null,
            CefMessageHandler? message = null, Action<CefPopupChange>? popup = null,
            Func<CefViewport>? viewport = null, CefScreenPoint? screenPoint = null, Func<int, bool>? closing = null,
            Action<nint, nint, bool>? frameConnection = null,
            Action<nint, cef_termination_status_t, int, string>? rendererTerminated = null,
            CefGetResourceRequestHandler? resourceRequestHandler = null, CefBeforeBrowse? beforeBrowse = null,
            CefDownloadCallbacks? download = null, Action<int, bool, bool, bool>? loadingStateChanged = null,
            Action<int, int, int, cef_rect_t[]>? imeRangeChanged = null, CefCursorChange? cursorChange = null,
            CefBorrowedPaint? borrowedPaint = null, Action<nint, string>? addressChanged = null)
        {
            if (paint != null && borrowedPaint != null)
            {
                throw new ArgumentException("Choose either copied or borrowed paint delivery.");
            }
            bool windowless = borrowedPaint != null || paint != null || scaleFactor.HasValue || popup != null || viewport != null;
            if (windowless && (width <= 0 || height <= 0))
            {
                throw new ArgumentOutOfRangeException(nameof(width), "CEF view dimensions must be positive.");
            }
            if (scaleFactor is float scale && (scale <= 0 || float.IsInfinity(scale) || float.IsNaN(scale)))
            {
                throw new ArgumentOutOfRangeException(nameof(scaleFactor));
            }

            var handlers = new Handlers { Message = message };
            try
            {
                handlers.LifeSpan = CefCallbackObject.Create<cef_life_span_handler_t>(new BrowserEvents(opened, closed, closing));
                var life = (cef_life_span_handler_t*)handlers.LifeSpan;
                life->on_after_created = AfterCreatedAddress;
                life->on_before_close = BeforeCloseAddress;
                if (closing != null) { life->do_close = DoCloseAddress; }
                if (windowless)
                {
                    var bounds = new cef_rect_t { width = width, height = height };
                    handlers.Render = CefCallbackObject.Create<cef_render_handler_t>(new Paint(bounds, paint, borrowedPaint, scaleFactor, popup, viewport, screenPoint, imeRangeChanged));
                    var render = (cef_render_handler_t*)handlers.Render;
                    render->get_view_rect = GetViewRectAddress;
                    if (scaleFactor.HasValue || viewport != null)
                    {
                        render->get_screen_info = GetScreenInfoAddress;
                    }
                    if (popup != null || screenPoint != null)
                    {
                        render->get_screen_point = GetScreenPointAddress;
                    }
                    if (popup != null)
                    {
                        render->on_popup_show = PopupShowAddress;
                        render->on_popup_size = PopupSizeAddress;
                    }
#if CEF_WINDOWS
                    if (imeRangeChanged != null) { render->on_ime_composition_range_changed = ImeRangeAddress; }
#endif
                    render->on_paint = OnPaintAddress;
                }
                if (navigation != null || loadingStateChanged != null)
                {
                    handlers.Load = CefLoadHandler.Create(navigation, loadingStateChanged);
                }
                if (frameConnection != null)
                {
                    handlers.Frame = CreateFrameHandler(frameConnection);
                }
                if (rendererTerminated != null || resourceRequestHandler != null || beforeBrowse != null)
                {
                    handlers.Request = CreateRequestHandler(rendererTerminated, resourceRequestHandler, beforeBrowse);
                }
#if CEF_WINDOWS
                if (cursorChange != null) { handlers.Display = CreateDisplayHandler(cursorChange, addressChanged); }
#endif
                if (download != null) { handlers.Download = CreateDownloadHandler(download); }

                nint pointer = CefCallbackObject.Create<cef_client_t>(handlers);
                var client = (cef_client_t*)pointer;
                client->get_life_span_handler = GetLifeSpanAddress;
                client->get_render_handler = GetRenderAddress;
                if (navigation != null || loadingStateChanged != null)
                {
                    client->get_load_handler = GetLoadAddress;
                }
                if (message != null)
                {
                    client->on_process_message_received = OnMessageAddress;
                }
                if (handlers.Frame != 0) { client->get_frame_handler = GetFrameHandlerAddress; }
                if (handlers.Request != 0) { client->get_request_handler = GetRequestHandlerAddress; }
#if CEF_WINDOWS
                if (handlers.Display != 0) { client->get_display_handler = Marshal.GetFunctionPointerForDelegate(GetDisplayHandler); }
#endif
                if (handlers.Download != 0) { client->get_download_handler = GetDownloadHandlerAddress; }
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

        private static nint GetLoad(nint self) => CefCallbackObject.Invoke<Handlers, nint>(
            self, "get_load_handler", 0, handlers => ReturnHandler(handlers.Load), 0);

        private static int OnMessage(nint self, nint browser, nint frame, cef_process_id_t source, nint message)
        {
            try
            {
                return CefCallbackObject.Invoke<Handlers, int>(self, "on_process_message_received", browser,
                    handlers => handlers.Message!(browser, frame, source, message) ? 1 : 0, 0);
            }
            finally
            {
                CefReference.Release(message);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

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

        private static int DoClose(nint self, nint browser)
        {
            try
            {
                return CefCallbackObject.Invoke<BrowserEvents, int>(self, "do_close", browser,
                    events => events.Closing!(CefBrowser.Identifier(browser)) ? 1 : 0, 0);
            }
            finally { CefReference.Release(browser); }
        }

        private static void GetViewRect(nint self, nint browser, nint rectangle)
        {
            try
            {
                *(cef_rect_t*)rectangle = CefCallbackObject.Invoke<Paint, cef_rect_t>(
                    self, "get_view_rect", browser, state => state.Viewport?.Invoke().Bounds ?? state.Bounds,
                    new cef_rect_t { width = 1, height = 1 });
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
                    if (state.Deliver == null && state.Borrowed == null)
                    {
                        return 0;
                    }
                    if (width <= 0 || height <= 0 || pixels == 0 || (count != 0 && rectangles == 0))
                    {
                        throw new ArgumentException("Invalid CEF paint buffer.");
                    }
                    int stride = checked(width * 4);
                    int length = checked(stride * height);
                    var dirty = new cef_rect_t[checked((int)count)];
                    for (int index = 0; index < dirty.Length; index++)
                    {
                        var rect = ((cef_rect_t*)rectangles)[index];
                        if (rect.x < 0 || rect.y < 0 || rect.width <= 0 || rect.height <= 0 ||
                            rect.width > width - rect.x || rect.height > height - rect.y)
                        {
                            throw new ArgumentException("CEF dirty rectangle is outside the paint buffer.");
                        }
                        dirty[index] = rect;
                    }
                    bool popup = type == cef_paint_element_type_t.PET_POPUP;
                    if (state.Borrowed != null)
                    {
                        state.Borrowed(CefBrowser.Identifier(browser), popup, dirty, pixels, width, height);
                    }
                    else
                    {
                        var copy = new byte[length];
                        Marshal.Copy(pixels, copy, 0, length);
                        state.Deliver!(new CefPaintFrame(CefBrowser.Identifier(browser), width, height, stride, popup, dirty, copy));
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        private static int GetScreenInfo(nint self, nint browser, nint info)
        {
            try
            {
                return CefCallbackObject.Invoke<Paint, int>(self, "get_screen_info", browser, state =>
                {
                    var screen = (cef_screen_info_t*)info;
                    var viewport = state.Viewport?.Invoke() ?? new CefViewport(state.Bounds, state.ScaleFactor.GetValueOrDefault(1));
                    screen->device_scale_factor = viewport.Scale;
                    screen->depth = 24;
                    screen->depth_per_component = 8;
                    screen->rect = viewport.Bounds;
                    screen->available_rect = viewport.Bounds;
                    return 1;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        private static int GetScreenPoint(nint self, nint browser, int x, int y, nint screenX, nint screenY)
        {
            try
            {
                return CefCallbackObject.Invoke<Paint, int>(self, "get_screen_point", browser, state =>
                {
                    if (state.ScreenPoint != null)
                    {
                        return state.ScreenPoint(x, y, out *(int*)screenX, out *(int*)screenY) ? 1 : 0;
                    }
                    float scale = state.ScaleFactor.GetValueOrDefault(1);
#if !CEF_WINDOWS && !CEF_LINUX
                    scale = 1;
#endif
                    *(int*)screenX = checked((int)Math.Round(x * scale, MidpointRounding.AwayFromZero));
                    *(int*)screenY = checked((int)Math.Round(y * scale, MidpointRounding.AwayFromZero));
                    return 1;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        private static void PopupChanged(nint self, nint browser, bool? visible, nint rectangle)
        {
            try
            {
                CefCallbackObject.Invoke<Paint, int>(self, "on_popup_change", browser, state =>
                {
                    cef_rect_t? bounds = rectangle != 0 ? *(cef_rect_t*)rectangle : (cef_rect_t?)null;
                    state.Popup!(new CefPopupChange(CefBrowser.Identifier(browser), visible, bounds));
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
        private static nint DoCloseAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, int>)&DoCloseEntry;
        private static nint GetLifeSpanAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetLifeSpanEntry;
        private static nint GetRenderAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetRenderEntry;
        private static nint GetLoadAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetLoadEntry;
        private static nint OnMessageAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, cef_process_id_t, nint, int>)&OnMessageEntry;
        private static nint AfterCreatedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&AfterCreatedEntry;
        private static nint BeforeCloseAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&BeforeCloseEntry;
        private static nint GetViewRectAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&GetViewRectEntry;
        private static nint GetScreenInfoAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int>)&GetScreenInfoEntry;
        private static nint GetScreenPointAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, int, int, nint, nint, int>)&GetScreenPointEntry;
        private static nint PopupShowAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, int, void>)&PopupShowEntry;
        private static nint PopupSizeAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&PopupSizeEntry;
        private static nint OnPaintAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, cef_paint_element_type_t, nuint, nint, nint, int, int, void>)&OnPaintEntry;
#else
        private static nint DoCloseAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, int>)&DoCloseEntry;
        private static nint GetLifeSpanAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetLifeSpanEntry;
        private static nint GetRenderAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetRenderEntry;
        private static nint GetLoadAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetLoadEntry;
        private static nint OnMessageAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, cef_process_id_t, nint, int>)&OnMessageEntry;
        private static nint AfterCreatedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&AfterCreatedEntry;
        private static nint BeforeCloseAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&BeforeCloseEntry;
        private static nint GetViewRectAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&GetViewRectEntry;
        private static nint GetScreenInfoAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&GetScreenInfoEntry;
        private static nint GetScreenPointAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, int, nint, nint, int>)&GetScreenPointEntry;
        private static nint PopupShowAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, void>)&PopupShowEntry;
        private static nint PopupSizeAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&PopupSizeEntry;
        private static nint OnPaintAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, cef_paint_element_type_t, nuint, nint, nint, int, int, void>)&OnPaintEntry;
#endif
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetLifeSpanEntry(nint self) => GetLifeSpan(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetRenderEntry(nint self) => GetRender(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetLoadEntry(nint self) => GetLoad(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static int OnMessageEntry(nint self, nint browser, nint frame, cef_process_id_t source, nint message) =>
            OnMessage(self, browser, frame, source, message);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void AfterCreatedEntry(nint self, nint browser) => BrowserEvent(self, browser, true);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void BeforeCloseEntry(nint self, nint browser) => BrowserEvent(self, browser, false);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static int DoCloseEntry(nint self, nint browser) => DoClose(self, browser);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void GetViewRectEntry(nint self, nint browser, nint rect) => GetViewRect(self, browser, rect);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static int GetScreenInfoEntry(nint self, nint browser, nint info) => GetScreenInfo(self, browser, info);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static int GetScreenPointEntry(nint self, nint browser, int x, int y, nint screenX, nint screenY) =>
            GetScreenPoint(self, browser, x, y, screenX, screenY);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void PopupShowEntry(nint self, nint browser, int show) => PopupChanged(self, browser, show != 0, 0);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void PopupSizeEntry(nint self, nint browser, nint rectangle) => PopupChanged(self, browser, null, rectangle);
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
        private delegate int BrowserClosingCallback(nint self, nint browser);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ViewCallback(nint self, nint browser, nint rect);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ScreenCallback(nint self, nint browser, nint info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ScreenPointCallback(nint self, nint browser, int x, int y, nint screenX, nint screenY);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void PopupShowCallback(nint self, nint browser, int show);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MessageCallback(nint self, nint browser, nint frame, cef_process_id_t source, nint message);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void PaintCallback(nint self, nint browser, cef_paint_element_type_t type, nuint count,
            nint rectangles, nint pixels, int width, int height);

        private static readonly HandlerGetter LifeSpanEntry = GetLifeSpan;
        private static readonly HandlerGetter RenderEntry = GetRender;
        private static readonly HandlerGetter LoadEntry = GetLoad;
        private static readonly MessageCallback MessageEntry = OnMessage;
        private static readonly BrowserCallback OpenEntry = (self, browser) => BrowserEvent(self, browser, true);
        private static readonly BrowserCallback CloseEntry = (self, browser) => BrowserEvent(self, browser, false);
        private static readonly BrowserClosingCallback ClosingEntry = DoClose;
        private static readonly ViewCallback RectEntry = GetViewRect;
        private static readonly ScreenCallback ScreenEntry = GetScreenInfo;
        private static readonly ScreenPointCallback PointEntry = GetScreenPoint;
        private static readonly PopupShowCallback ShowEntry = (self, browser, show) => PopupChanged(self, browser, show != 0, 0);
        private static readonly ViewCallback SizeEntry = (self, browser, rect) => PopupChanged(self, browser, null, rect);
        private static readonly PaintCallback PaintEntry = OnPaint;
        private static readonly nint GetLifeSpanAddress = Marshal.GetFunctionPointerForDelegate(LifeSpanEntry);
        private static readonly nint GetRenderAddress = Marshal.GetFunctionPointerForDelegate(RenderEntry);
        private static readonly nint GetLoadAddress = Marshal.GetFunctionPointerForDelegate(LoadEntry);
        private static readonly nint OnMessageAddress = Marshal.GetFunctionPointerForDelegate(MessageEntry);
        private static readonly nint AfterCreatedAddress = Marshal.GetFunctionPointerForDelegate(OpenEntry);
        private static readonly nint BeforeCloseAddress = Marshal.GetFunctionPointerForDelegate(CloseEntry);
        private static readonly nint DoCloseAddress = Marshal.GetFunctionPointerForDelegate(ClosingEntry);
        private static readonly nint GetViewRectAddress = Marshal.GetFunctionPointerForDelegate(RectEntry);
        private static readonly nint GetScreenInfoAddress = Marshal.GetFunctionPointerForDelegate(ScreenEntry);
        private static readonly nint GetScreenPointAddress = Marshal.GetFunctionPointerForDelegate(PointEntry);
        private static readonly nint PopupShowAddress = Marshal.GetFunctionPointerForDelegate(ShowEntry);
        private static readonly nint PopupSizeAddress = Marshal.GetFunctionPointerForDelegate(SizeEntry);
        private static readonly nint OnPaintAddress = Marshal.GetFunctionPointerForDelegate(PaintEntry);
#endif
    }
}
