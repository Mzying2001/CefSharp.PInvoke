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
    internal readonly struct CefNavigation
    {
        internal CefNavigation(int browserId, string frameId, string url, int statusCode, string? error)
        {
            BrowserId = browserId;
            FrameId = frameId;
            Url = url;
            StatusCode = statusCode;
            Error = error;
        }

        internal int BrowserId { get; }
        internal string FrameId { get; }
        internal string Url { get; }
        internal int StatusCode { get; }
        internal string? Error { get; }
    }

    internal static unsafe class CefLoadHandler
    {
        private sealed class Callbacks
        {
            internal CefPageCallbacks? Page;
            internal Action<CefNavigation>? Navigation;
            internal Action<int, bool, bool, bool>? Loading;
        }

        internal static nint Create(Action<CefNavigation>? navigation, Action<int, bool, bool, bool>? loading, CefPageCallbacks? page = null)
        {
            nint handler = CefCallbackObject.Create<cef_load_handler_t>(new Callbacks { Navigation = navigation, Loading = loading, Page = page });
            var load = (cef_load_handler_t*)handler;
            if (page != null) { load->on_load_start = Marshal.GetFunctionPointerForDelegate(Start); }
            if (navigation != null || page != null)
            {
                load->on_load_end = LoadEndAddress;
                load->on_load_error = LoadErrorAddress;
            }
            if (loading != null) { load->on_loading_state_change = LoadingAddress; }
            return handler;
        }

#if CEF_WINDOWS
        private static nint LoadingAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, int, int, int, void>)&Loading;
#else
        private static nint LoadingAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, int, int, void>)&Loading;
#endif
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void Loading(nint self, nint browser, int loading, int back, int forward)
        {
            try
            {
                CefCallbackObject.Invoke<Callbacks, int>(self, "on_loading_state_change", browser, callbacks =>
                {
                    callbacks.Loading!(CefBrowser.Identifier(browser), loading != 0, back != 0, forward != 0);
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(browser); }
        }

        private delegate void StartCallback(nint self, nint browser, nint frame, cef_transition_type_t transition);
        private static readonly StartCallback Start = (self, browser, frame, transition) =>
        {
            try
            {
                CefCallbackObject.Invoke<Callbacks, int>(self, "on_load_start", browser, state =>
                {
                    state.Page?.Start?.Invoke(browser, frame, (int)transition);
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        };

        private static void Complete(nint self, nint browser, nint frame, int status, nint text, nint failedUrl)
        {
            try
            {
                CefCallbackObject.Invoke<Callbacks, int>(self, "on_load_complete", browser, deliver =>
                {
                    var nativeFrame = (cef_frame_t*)frame;
                    deliver.Page?.Complete?.Invoke(browser, frame, status,
                        failedUrl == 0 ? null : CefStrings.Read((cef_string_utf16_t*)text),
                        CefStrings.Read((cef_string_utf16_t*)failedUrl));
                    if (deliver.Navigation != null && nativeFrame->is_main_fn(frame) != 0)
                    {
                        string? error = failedUrl == 0 ? null : $"{status}: {CefStrings.Read((cef_string_utf16_t*)text)}";
                        string url = failedUrl == 0 ? CefStrings.TakeUserFree(nativeFrame->get_url_fn(frame)) ?? string.Empty :
                            CefStrings.Read((cef_string_utf16_t*)failedUrl);
                        string frameId = CefStrings.TakeUserFree(nativeFrame->get_identifier_fn(frame)) ?? string.Empty;
                        deliver.Navigation!(new CefNavigation(CefBrowser.Identifier(browser), frameId, url, status, error));
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

#if CEF_WINDOWS
        private static nint LoadEndAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int, void>)&LoadEnd;
        private static nint LoadErrorAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, cef_errorcode_t, nint, nint, void>)&LoadError;
#else
        private static nint LoadEndAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int, void>)&LoadEnd;
        private static nint LoadErrorAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, cef_errorcode_t, nint, nint, void>)&LoadError;
#endif
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void LoadEnd(nint self, nint browser, nint frame, int status) => Complete(self, browser, frame, status, 0, 0);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void LoadError(nint self, nint browser, nint frame, cef_errorcode_t code, nint text, nint failedUrl) =>
            Complete(self, browser, frame, (int)code, text, failedUrl);
    }
}
