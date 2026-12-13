#if CEF_WINDOWS
using Backend.Cef.Interop;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Backend.Cef
{
    internal static unsafe partial class CefClient
    {
#if NET8_0_OR_GREATER
        private static nint ImeRangeAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nuint, nint, void>)&ImeRangeChanged;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
#else
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ImeCallback(nint self, nint browser, nint range, nuint count, nint bounds);
        private static readonly ImeCallback ImeEntry = ImeRangeChanged;
        private static readonly nint ImeRangeAddress = Marshal.GetFunctionPointerForDelegate(ImeEntry);
#endif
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
#endif
