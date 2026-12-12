#if CEF_WINDOWS
using Backend.Cef.Interop;
using System.Runtime.InteropServices;

namespace Backend.Cef
{
    internal static unsafe partial class CefClient
    {
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint DisplayHandlerGetter(nint self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CursorCallback(nint self, nint browser, nint cursor, cef_cursor_type_t type, nint info);

        private static readonly DisplayHandlerGetter GetDisplayHandler = self =>
            CefCallbackObject.Invoke<Handlers, nint>(self, "get_display_handler", 0, state => ReturnHandler(state.Display), 0);

        private static readonly CursorCallback OnCursorChange = (self, browser, cursor, type, info) =>
        {
            try
            {
                return CefCallbackObject.Invoke<CefCursorChange, int>(self, "on_cursor_change", browser,
                    change => change(browser, cursor, (int)type, info) ? 1 : 0, 0);
            }
            finally { CefReference.Release(browser); }
        };

        private static nint CreateDisplayHandler(CefCursorChange change)
        {
            nint pointer = CefCallbackObject.Create<cef_display_handler_t>(change);
            ((cef_display_handler_t*)pointer)->on_cursor_change = Marshal.GetFunctionPointerForDelegate(OnCursorChange);
            return pointer;
        }
    }
}
#endif
