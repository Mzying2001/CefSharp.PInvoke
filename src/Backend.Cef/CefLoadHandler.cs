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
        internal static nint Create(Action<CefNavigation> navigation)
        {
            nint handler = CefCallbackObject.Create<cef_load_handler_t>(navigation);
            var load = (cef_load_handler_t*)handler;
            load->on_load_end = LoadEndAddress;
            load->on_load_error = LoadErrorAddress;
            return handler;
        }

        private static void Complete(nint self, nint browser, nint frame, int status, nint text, nint failedUrl)
        {
            try
            {
                CefCallbackObject.Invoke<Action<CefNavigation>, int>(self, "on_load_complete", browser, deliver =>
                {
                    var nativeFrame = (cef_frame_t*)frame;
                    if (nativeFrame->is_main_fn(frame) != 0)
                    {
                        string? error = failedUrl == 0 ? null : $"{status}: {CefStrings.Read((cef_string_utf16_t*)text)}";
                        string url = failedUrl == 0 ? CefStrings.TakeUserFree(nativeFrame->get_url_fn(frame)) ?? string.Empty :
                            CefStrings.Read((cef_string_utf16_t*)failedUrl);
                        string frameId = CefStrings.TakeUserFree(nativeFrame->get_identifier_fn(frame)) ?? string.Empty;
                        deliver(new CefNavigation(CefBrowser.Identifier(browser), frameId, url, status, error));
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

#if NET8_0_OR_GREATER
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
#else
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void LoadEndCallback(nint self, nint browser, nint frame, int status);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void LoadErrorCallback(nint self, nint browser, nint frame, cef_errorcode_t code, nint text, nint failedUrl);

        private static readonly LoadEndCallback LoadEnd = (self, browser, frame, status) => Complete(self, browser, frame, status, 0, 0);
        private static readonly LoadErrorCallback LoadError = (self, browser, frame, code, text, failedUrl) =>
            Complete(self, browser, frame, (int)code, text, failedUrl);
        private static readonly nint LoadEndAddress = Marshal.GetFunctionPointerForDelegate(LoadEnd);
        private static readonly nint LoadErrorAddress = Marshal.GetFunctionPointerForDelegate(LoadError);
#endif
    }
}
