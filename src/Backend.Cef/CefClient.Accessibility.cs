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
        private static nint AccessibilityAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetAccessibility;
#else
        private static nint AccessibilityAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetAccessibility;
#endif

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetAccessibility(nint self) =>
            CefCallbackObject.Invoke<Paint, nint>(self, "get_accessibility_handler", 0, state =>
            {
                var handler = (cef_accessibility_handler_t*)CefCallbackObject.Create<cef_accessibility_handler_t>(state.Accessibility!);
#if CEF_WINDOWS
                handler->on_accessibility_tree_change = (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&TreeChange;
                handler->on_accessibility_location_change = (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&LocationChange;
#else
                handler->on_accessibility_tree_change = (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&TreeChange;
                handler->on_accessibility_location_change = (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&LocationChange;
#endif
                return (nint)handler;
            }, 0);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void TreeChange(nint self, nint value) => DispatchAccessibility(self, value, true);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void LocationChange(nint self, nint value) => DispatchAccessibility(self, value, false);

        private static void DispatchAccessibility(nint self, nint value, bool tree)
        {
            if (value == 0) { return; }
            try
            {
                CefCallbackObject.Invoke<Action<bool, nint>, int>(self, "accessibility", 0, callback =>
                {
                    callback(tree, value);
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(value); }
        }
    }
}
