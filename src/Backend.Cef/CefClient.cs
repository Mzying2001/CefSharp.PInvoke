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
            internal CefPageCallbacks? Callbacks;
            internal nint LifeSpan;
            internal nint Render;
            internal nint Load;
            internal nint Frame;
            internal nint Request;
            internal nint Find;
            internal nint Display;
            internal nint Download;
            internal CefMessageHandler? Message;

            public void Dispose()
            {
                if (Find != 0) { CefReference.Release(Find); }
                if (Display != 0) { CefReference.Release(Display); }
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
            internal CefPageCallbacks? Page;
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
            internal Func<nint, int, int, int, bool>? StartDrag;
            internal Action<int>? DragCursor;
            internal Action<int, cef_text_input_mode_t>? VirtualKeyboard;
#if CEF_WINDOWS
            internal Action<int, bool, cef_rect_t[], nint, int>? AcceleratedPaint;
#endif
            internal Action<bool, nint>? Accessibility;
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
            CefBorrowedPaint? borrowedPaint = null, Action<nint, string>? addressChanged = null,
            Action<bool, nint>? accessibility = null, CefFrameEvent? frameEvent = null, CefPageCallbacks? page = null)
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

            var handlers = new Handlers { Message = message, Callbacks = page };
            try
            {
                handlers.LifeSpan = CefCallbackObject.Create<cef_life_span_handler_t>(new BrowserEvents(opened, closed, closing) { Page = page });
                var life = (cef_life_span_handler_t*)handlers.LifeSpan;
                if (page?.BeforePopup != null) { life->on_before_popup = Marshal.GetFunctionPointerForDelegate(BeforePopup); }
                life->on_after_created = AfterCreatedAddress;
                life->on_before_close = BeforeCloseAddress;
                if (closing != null) { life->do_close = DoCloseAddress; }
                if (windowless)
                {
                    var bounds = new cef_rect_t { width = width, height = height };
                    var paintState = new Paint(bounds, paint, borrowedPaint, scaleFactor, popup, viewport, screenPoint, imeRangeChanged)
                    {
                        Accessibility = accessibility, StartDrag = page?.StartDrag,
                        DragCursor = page?.DragCursor, VirtualKeyboard = page?.VirtualKeyboard
                    };
                    handlers.Render = CefCallbackObject.Create<cef_render_handler_t>(paintState);
                    var render = (cef_render_handler_t*)handlers.Render;
                    if (accessibility != null) { render->get_accessibility_handler = AccessibilityAddress; }
                    if (page?.StartDrag != null) { render->start_dragging = Marshal.GetFunctionPointerForDelegate(StartDragging); }
                    if (page?.DragCursor != null) { render->update_drag_cursor = Marshal.GetFunctionPointerForDelegate(UpdateDrag); }
                    if (page?.VirtualKeyboard != null)
                        render->on_virtual_keyboard_requested = Marshal.GetFunctionPointerForDelegate(VirtualKeyboardRequested);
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
                    if (page?.AcceleratedPaint != null)
                    {
                        paintState.AcceleratedPaint = page.AcceleratedPaint;
                        render->on_accelerated_paint = (nint)(delegate* unmanaged[Stdcall]<nint, nint, cef_paint_element_type_t, nuint, nint, nint, void>)&AcceleratedPaintEntry;
                    }
                    if (imeRangeChanged != null) { render->on_ime_composition_range_changed = ImeRangeAddress; }
#endif
                    render->on_paint = OnPaintAddress;
                }
                if (navigation != null || loadingStateChanged != null || page != null)
                {
                    handlers.Load = CefLoadHandler.Create(navigation, loadingStateChanged, page);
                }
                if (frameConnection != null || frameEvent != null)
                {
                    handlers.Frame = CreateFrameHandler(frameConnection, frameEvent);
                }
                if (rendererTerminated != null || resourceRequestHandler != null || beforeBrowse != null)
                {
                    handlers.Request = CreateRequestHandler(rendererTerminated, resourceRequestHandler, beforeBrowse, page);
                }
                if (cursorChange != null || page != null)
                {
                    handlers.Display = CreateDisplayHandler(cursorChange, addressChanged, page);
                }
                if (download != null) { handlers.Download = CreateDownloadHandler(download); }

                nint pointer = CefCallbackObject.Create<cef_client_t>(handlers);
                var client = (cef_client_t*)pointer;
                client->get_life_span_handler = GetLifeSpanAddress;
                client->get_render_handler = GetRenderAddress;
                if (navigation != null || loadingStateChanged != null || page != null)
                {
                    client->get_load_handler = GetLoadAddress;
                }
                if (message != null)
                {
                    client->on_process_message_received = OnMessageAddress;
                }
                if (handlers.Frame != 0) { client->get_frame_handler = GetFrameHandlerAddress; }
                if (handlers.Request != 0) { client->get_request_handler = GetRequestHandlerAddress; }
                if (page?.ContextMenu != null) { client->get_context_menu_handler = Marshal.GetFunctionPointerForDelegate(GetContextMenu); }
                if (page?.Dialog != null) { client->get_dialog_handler = Marshal.GetFunctionPointerForDelegate(GetDialog); }
                if (page?.JsDialog != null) { client->get_jsdialog_handler = Marshal.GetFunctionPointerForDelegate(GetJsDialog); }
                if (page?.Permission != null) { client->get_permission_handler = Marshal.GetFunctionPointerForDelegate(GetPermission); }
                if (page?.Drag != null) { client->get_drag_handler = Marshal.GetFunctionPointerForDelegate(GetDrag); }
                if (page?.Focus != null) { client->get_focus_handler = Marshal.GetFunctionPointerForDelegate(GetFocus); }
                if (page?.Keyboard != null) { client->get_keyboard_handler = Marshal.GetFunctionPointerForDelegate(GetKeyboard); }
                if (page?.Audio != null) { client->get_audio_handler = Marshal.GetFunctionPointerForDelegate(GetAudio); }
                if (page?.FindResult != null)
                {
                    handlers.Find = CefCallbackObject.Create<cef_find_handler_t>(page);
                    ((cef_find_handler_t*)handlers.Find)->on_find_result = Marshal.GetFunctionPointerForDelegate(FindResult);
                    client->get_find_handler = Marshal.GetFunctionPointerForDelegate(GetFind);
                }
                if (handlers.Display != 0) { client->get_display_handler = Marshal.GetFunctionPointerForDelegate(GetDisplayHandler); }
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

        private static readonly DisplayHandlerGetter GetContextMenu = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_context_menu_handler", 0, state => state.Callbacks!.ContextMenu!(), 0);

        private static readonly DisplayHandlerGetter GetDialog = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_dialog_handler", 0, state => state.Callbacks!.Dialog!(), 0);

        private static readonly DisplayHandlerGetter GetJsDialog = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_jsdialog_handler", 0, state => state.Callbacks!.JsDialog!(), 0);

        private static readonly DisplayHandlerGetter GetPermission = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_permission_handler", 0, state => state.Callbacks!.Permission!(), 0);

        private static readonly DisplayHandlerGetter GetDrag = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_drag_handler", 0, state => state.Callbacks!.Drag!(), 0);

        private static readonly DisplayHandlerGetter GetFocus = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_focus_handler", 0, state => state.Callbacks!.Focus!(), 0);

        private static readonly DisplayHandlerGetter GetKeyboard = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_keyboard_handler", 0, state => state.Callbacks!.Keyboard!(), 0);

        private static readonly DisplayHandlerGetter GetAudio = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_audio_handler", 0, state => state.Callbacks!.Audio!(), 0);

        private static readonly DisplayHandlerGetter GetFind = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_find_handler", 0, state => ReturnHandler(state.Find), 0);

        private delegate int StartDragCallback(nint self, nint browser, nint data, int mask, int x, int y);
        private static readonly StartDragCallback StartDragging = (self, browser, data, mask, x, y) =>
        {
            using var owned = CefReference.Take(browser);
            using var payload = CefReference.Take(data);
            return CefCallbackObject.Invoke<Paint, int>(self, "start dragging", browser,
                state => state.StartDrag!(data, mask, x, y) ? 1 : 0, 0);
        };

        private delegate void KeyboardRequest(nint self, nint browser, cef_text_input_mode_t mode);
        private static readonly KeyboardRequest VirtualKeyboardRequested = (self, browser, mode) =>
        {
            using var owned = CefReference.Take(browser);
            CefCallbackObject.Invoke<Paint, int>(self, "on_virtual_keyboard_requested", browser,
                state => { state.VirtualKeyboard!(CefBrowser.Identifier(browser), mode); return 0; }, 0);
        };

        private delegate void DragCursorCallback(nint self, nint browser, int mask);
        private static readonly DragCursorCallback UpdateDrag = (self, browser, mask) =>
        {
            using var owned = CefReference.Take(browser);
            CefCallbackObject.Invoke<Paint, int>(self, "drag cursor", browser,
                state => { state.DragCursor!(mask); return 0; }, 0);
        };

        private delegate void FindCallback(nint self, nint browser, int id, int count, nint rect, int ordinal, int final);
        private static readonly FindCallback FindResult = (self, browser, id, count, rect, ordinal, final) =>
        {
            using var owned = CefReference.Take(browser);
            CefCallbackObject.Invoke<CefPageCallbacks, int>(self, "find result", id, page =>
            {
                page.FindResult!(browser, id, count, rect == 0 ? default : *(cef_rect_t*)rect, ordinal, final != 0);
                return 0;
            }, 0);
        };

        private delegate int PopupCallback(nint self, nint browser, nint frame, int id, nint url, nint name,
            cef_window_open_disposition_t disposition, int gesture, nint features, nint window, nint client,
            nint settings, nint extra, nint noScript);

        private static readonly PopupCallback BeforePopup = (self, browser, frame, _, url, name, disposition,
            gesture, features, window, client, settings, extra, noScript) =>
        {
            // The bridge transfers a reference for each non-null input, including in/out pointers.
            using var originalClient = client != 0 && *(nint*)client != 0 ? CefReference.Take(*(nint*)client) : null;
            using var originalExtra = extra != 0 && *(nint*)extra != 0 ? CefReference.Take(*(nint*)extra) : null;
            using var ownedBrowser = CefReference.Take(browser);
            using var ownedFrame = CefReference.Take(frame);
            return CefCallbackObject.Invoke<BrowserEvents, int>(self, "before popup", browser, events =>
                events.Page!.BeforePopup!(browser, frame, CefStrings.Read((cef_string_utf16_t*)url),
                    CefStrings.Read((cef_string_utf16_t*)name), (int)disposition, gesture != 0,
                    features, window, settings, noScript, client) ? 1 : 0, 1);
        };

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

#if CEF_WINDOWS
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void AcceleratedPaintEntry(nint self, nint browser, cef_paint_element_type_t type,
            nuint count, nint rectangles, nint info)
        {
            try
            {
                CefCallbackObject.Invoke<Paint, int>(self, "on_accelerated_paint", browser, state =>
                {
                    var frame = (cef_accelerated_paint_info_t*)info;
                    if (frame == null || frame->size < (nuint)sizeof(cef_accelerated_paint_info_t) ||
                        frame->shared_texture_handle == 0 || count == 0 || rectangles == 0)
                        throw new ArgumentException("Invalid accelerated paint frame.");
                    // CEF owns the texture. Consumers must open it before this callback returns.
                    var dirty = new ReadOnlySpan<cef_rect_t>((void*)rectangles, checked((int)count)).ToArray();
                    state.AcceleratedPaint?.Invoke(CefBrowser.Identifier(browser), type == cef_paint_element_type_t.PET_POPUP,
                        dirty, frame->shared_texture_handle, (int)frame->format);
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(browser); }
        }
#endif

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
    }
}
