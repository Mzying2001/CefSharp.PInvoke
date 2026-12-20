using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;

namespace Backend.Cef
{
    internal sealed class CefPageCallbacks
    {
        internal Action<nint, nint, string, (string Function, int Line, int Column, string Source)[]>? UncaughtException;
        internal Func<nint, nint, string, string, int, bool, nint, nint, nint, nint, nint, bool>? BeforePopup;
        internal Action<nint, int, int, cef_rect_t, int, bool>? FindResult;
        internal Func<nint>? ContextMenu;
        internal Func<nint>? Dialog;
        internal Func<nint>? JsDialog;
        internal Func<nint>? Permission;
        internal Func<nint, int, int, int, bool>? StartDrag;
        internal Action<int>? DragCursor;
        internal Action<int, cef_text_input_mode_t>? VirtualKeyboard;
#if CEF_WINDOWS
        internal Action<int, bool, cef_rect_t[], nint, int>? AcceleratedPaint;
#endif
        internal Func<nint>? Drag;
        internal Func<nint>? Focus;
        internal Func<nint>? Keyboard;
        internal Func<nint>? Audio;
        internal Action<nint>? RenderViewReady;
        internal Action<nint, nint, object?>? JavascriptMessage;
        internal Action<nint>? DocumentAvailable;
        internal Func<nint, nint, string, int, bool, bool>? OpenFromTab;
        internal Func<nint, int, string, nint, nint, bool>? CertificateError;
        internal Func<nint, bool, string, int, nuint, nint, nint, bool>? SelectCertificate;
        internal Func<nint, string, bool, string, int, string, string, nint, bool>? Credentials;
        internal Action<nint, nint, string, System.Collections.Generic.Dictionary<string, string>>? FocusedNode;
        internal Action<nint, nint, int>? Start;
        internal Action<nint, nint, int, string?, string>? Complete;
        internal Action<nint, string>? Title;
        internal Action<nint, string>? Status;
        internal Func<nint, string, bool>? Tooltip;
        internal Func<nint, int, string, string, int, bool>? Console;
        internal Action<nint, double>? Progress;
        internal Action<nint, bool>? Fullscreen;
        internal Action<nint, string[]>? Icons;
        internal Func<nint, int, int, bool>? Resize;
    }

    internal static unsafe partial class CefClient
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint DisplayHandlerGetter(nint self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CursorCallback(nint self, nint browser, nint cursor, cef_cursor_type_t type, nint info);

        private sealed class Display(CefCursorChange? cursor, Action<nint, string>? address, CefPageCallbacks? page)
        {
            internal CefPageCallbacks? Page { get; } = page;
            internal CefCursorChange? Cursor { get; } = cursor;
            internal Action<nint, string>? Address { get; } = address;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void AddressCallback(nint self, nint browser, nint frame, nint url);

        private static readonly AddressCallback OnAddressChange = (self, browser, frame, url) =>
        {
            try
            {
                CefCallbackObject.Invoke<Display, int>(self, "on_address_change", browser, display =>
                {
                    if (((cef_frame_t*)frame)->is_main_fn(frame) != 0)
                    {
                        display.Address?.Invoke(browser, CefStrings.Read((cef_string_utf16_t*)url));
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        };

        private static readonly DisplayHandlerGetter GetDisplayHandler = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_display_handler", 0, state => ReturnHandler(state.Display), 0);

        private static readonly CursorCallback OnCursorChange = (self, browser, cursor, type, info) =>
        {
            try
            {
                return CefCallbackObject.Invoke<Display, int>(self, "on_cursor_change", browser,
                    change => change.Cursor?.Invoke(browser, cursor, (int)type, info) == true ? 1 : 0, 0);
            }
            finally { CefReference.Release(browser); }
        };

        private delegate void TextCallback(nint self, nint browser, nint value);
        private delegate int HandledCallback(nint self, nint browser, nint value);
        private delegate int ConsoleCallback(nint self, nint browser, int level, nint message, nint source, int line);
        private delegate void ProgressCallback(nint self, nint browser, double progress);
        private delegate void FullscreenCallback(nint self, nint browser, int fullscreen);

        private static int DispatchDisplay(nint self, nint browser, Func<CefPageCallbacks, bool?> action)
        {
            try
            {
                return CefCallbackObject.Invoke<Display, int>(self, "display", browser,
                    state => state.Page != null && action(state.Page) == true ? 1 : 0, 0);
            }
            finally { CefReference.Release(browser); }
        }

        private static string Text(nint value) => CefStrings.Read((cef_string_utf16_t*)value);
        private static readonly TextCallback Title = (self, browser, value) =>
            DispatchDisplay(self, browser, page => { page.Title?.Invoke(browser, Text(value)); return false; });
        private static readonly TextCallback Status = (self, browser, value) =>
            DispatchDisplay(self, browser, page => { page.Status?.Invoke(browser, Text(value)); return false; });
        private static readonly HandledCallback Tooltip = (self, browser, value) =>
            DispatchDisplay(self, browser, page => page.Tooltip?.Invoke(browser, Text(value)));
        private static readonly ConsoleCallback ConsoleMessage = (self, browser, level, message, source, line) =>
            DispatchDisplay(self, browser, page => page.Console?.Invoke(browser, level, Text(message), Text(source), line));
        private static readonly ProgressCallback Progress = (self, browser, progress) =>
            DispatchDisplay(self, browser, page => { page.Progress?.Invoke(browser, progress); return false; });
        private static readonly FullscreenCallback Fullscreen = (self, browser, fullscreen) =>
            DispatchDisplay(self, browser, page => { page.Fullscreen?.Invoke(browser, fullscreen != 0); return false; });
        private static readonly HandledCallback Resize = (self, browser, value) =>
            DispatchDisplay(self, browser, page => page.Resize?.Invoke(browser, ((cef_size_t*)value)->width, ((cef_size_t*)value)->height));
        private static readonly TextCallback Icons = (self, browser, list) =>
            DispatchDisplay(self, browser, page =>
            {
                var urls = new string[checked((int)NativeMethods.cef_string_list_size(list))];
                for (int i = 0; i < urls.Length; i++)
                {
                    cef_string_utf16_t url = default;
                    NativeMethods.cef_string_list_value(list, (nuint)i, (nint)(&url));
                    urls[i] = CefStrings.TakeOutput(&url);
                }
                page.Icons?.Invoke(browser, urls);
                return false;
            });

        private static nint CreateDisplayHandler(CefCursorChange? change, Action<nint, string>? address, CefPageCallbacks? page)
        {
            nint pointer = CefCallbackObject.Create<cef_display_handler_t>(new Display(change, address, page));
            var handler = (cef_display_handler_t*)pointer;
            handler->on_title_change = Marshal.GetFunctionPointerForDelegate(Title);
            handler->on_status_message = Marshal.GetFunctionPointerForDelegate(Status);
            handler->on_tooltip = Marshal.GetFunctionPointerForDelegate(Tooltip);
            handler->on_console_message = Marshal.GetFunctionPointerForDelegate(ConsoleMessage);
            handler->on_loading_progress_change = Marshal.GetFunctionPointerForDelegate(Progress);
            handler->on_fullscreen_mode_change = Marshal.GetFunctionPointerForDelegate(Fullscreen);
            handler->on_favicon_urlchange = Marshal.GetFunctionPointerForDelegate(Icons);
            handler->on_auto_resize = Marshal.GetFunctionPointerForDelegate(Resize);
            ((cef_display_handler_t*)pointer)->on_address_change = Marshal.GetFunctionPointerForDelegate(OnAddressChange);
            ((cef_display_handler_t*)pointer)->on_cursor_change = Marshal.GetFunctionPointerForDelegate(OnCursorChange);
            return pointer;
        }
    }
}
