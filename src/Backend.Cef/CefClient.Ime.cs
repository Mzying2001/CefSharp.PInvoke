using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Cef
{
    internal static unsafe partial class CefClient
    {
#if CEF_WINDOWS
        private static nint ImeRangeAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nuint, nint, void>)&ImeRangeChanged;
#else
        private static nint ImeRangeAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nuint, nint, void>)&ImeRangeChanged;
#endif

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void ImeRangeChanged(nint self, nint browser, nint range, nuint count, nint bounds)
        {
            try
            {
                CefCallbackObject.Invoke<Paint, int>(self, "on_ime_composition_range_changed", browser, state =>
                {
                    if (range == 0 || (count != 0 && bounds == 0))
                    {
                        throw new ArgumentException("Missing CEF IME range or character bounds.");
                    }
                    var selected = *(cef_range_t*)range;
                    var rectangles = new cef_rect_t[checked((int)count)];
                    for (int i = 0; i < rectangles.Length; i++) { rectangles[i] = ((cef_rect_t*)bounds)[i]; }
                    state.ImeRangeChanged?.Invoke(CefBrowser.Identifier(browser), unchecked((int)selected.from),
                        unchecked((int)selected.to), rectangles);
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(browser); }
        }
    }
}
