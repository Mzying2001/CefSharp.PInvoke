#if CEF_WINDOWS
using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;

namespace Backend.Cef
{
    internal static unsafe partial class CefClient
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint DisplayHandlerGetter(nint self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CursorCallback(nint self, nint browser, nint cursor, cef_cursor_type_t type, nint info);

        private sealed class Display(CefCursorChange cursor, Action<nint, string>? address)
        {
            internal CefCursorChange Cursor { get; } = cursor;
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
                    change => change.Cursor(browser, cursor, (int)type, info) ? 1 : 0, 0);
            }
            finally { CefReference.Release(browser); }
        };

        private static nint CreateDisplayHandler(CefCursorChange change, Action<nint, string>? address)
        {
            nint pointer = CefCallbackObject.Create<cef_display_handler_t>(new Display(change, address));
            ((cef_display_handler_t*)pointer)->on_address_change = Marshal.GetFunctionPointerForDelegate(OnAddressChange);
            ((cef_display_handler_t*)pointer)->on_cursor_change = Marshal.GetFunctionPointerForDelegate(OnCursorChange);
            return pointer;
        }
    }
}
#endif
