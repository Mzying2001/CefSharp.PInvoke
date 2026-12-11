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
        private static nint CreateFrameHandler(Action<nint, nint, bool> callback)
        {
            nint pointer = CefCallbackObject.Create<cef_frame_handler_t>(callback);
            var handler = (cef_frame_handler_t*)pointer;
            handler->on_frame_attached = FrameAttachedAddress;
            handler->on_frame_detached = FrameDetachedAddress;
            return pointer;
        }

        private static nint CreateRequestHandler(Action<nint, cef_termination_status_t, int, string> callback)
        {
            nint pointer = CefCallbackObject.Create<cef_request_handler_t>(callback);
            ((cef_request_handler_t*)pointer)->on_render_process_terminated = RendererTerminatedAddress;
            return pointer;
        }

        private static nint GetFrameHandler(nint self) => CefCallbackObject.Invoke<Handlers, nint>(
            self, "get_frame_handler", 0, state => ReturnHandler(state.Frame), 0);

        private static nint GetRequestHandler(nint self) => CefCallbackObject.Invoke<Handlers, nint>(
            self, "get_request_handler", 0, state => ReturnHandler(state.Request), 0);

        private static void OnFrameAttached(nint self, nint browser, nint frame, int reattached) =>
            OnFrameConnection(self, browser, frame, true, reattached != 0);

        private static void OnFrameDetached(nint self, nint browser, nint frame) =>
            OnFrameConnection(self, browser, frame, false, true);

        private static void OnFrameConnection(nint self, nint browser, nint frame, bool attached, bool notify)
        {
            try
            {
                if (notify)
                {
                    CefCallbackObject.Invoke<Action<nint, nint, bool>, int>(self, "frame connection", browser, callback =>
                    {
                        CefThreads.Require(cef_thread_id_t.TID_UI);
                        callback(browser, frame, attached);
                        return 0;
                    }, 0);
                }
            }
            finally
            {
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        private static void OnRendererTerminated(nint self, nint browser, cef_termination_status_t status, int code, nint error)
        {
            try
            {
                CefCallbackObject.Invoke<Action<nint, cef_termination_status_t, int, string>, int>(
                    self, "on_render_process_terminated", browser, callback =>
                    {
                        CefThreads.Require(cef_thread_id_t.TID_UI);
                        callback(browser, status, code, CefStrings.Read((cef_string_utf16_t*)error));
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
        private static nint GetFrameHandlerAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetFrameHandlerEntry;
        private static nint GetRequestHandlerAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetRequestHandlerEntry;
        private static nint FrameAttachedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int, void>)&FrameAttachedEntry;
        private static nint FrameDetachedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&FrameDetachedEntry;
        private static nint RendererTerminatedAddress =>
            (nint)(delegate* unmanaged[Stdcall]<nint, nint, cef_termination_status_t, int, nint, void>)&RendererTerminatedEntry;
#else
        private static nint GetFrameHandlerAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetFrameHandlerEntry;
        private static nint GetRequestHandlerAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetRequestHandlerEntry;
        private static nint FrameAttachedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int, void>)&FrameAttachedEntry;
        private static nint FrameDetachedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&FrameDetachedEntry;
        private static nint RendererTerminatedAddress =>
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, cef_termination_status_t, int, nint, void>)&RendererTerminatedEntry;
#endif
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetFrameHandlerEntry(nint self) => GetFrameHandler(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetRequestHandlerEntry(nint self) => GetRequestHandler(self);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void FrameAttachedEntry(nint self, nint browser, nint frame, int reattached) =>
            OnFrameAttached(self, browser, frame, reattached);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void FrameDetachedEntry(nint self, nint browser, nint frame) => OnFrameDetached(self, browser, frame);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void RendererTerminatedEntry(nint self, nint browser, cef_termination_status_t status, int code, nint error) =>
            OnRendererTerminated(self, browser, status, code, error);
#else
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FrameAttachedCallback(nint self, nint browser, nint frame, int reattached);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FrameDetachedCallback(nint self, nint browser, nint frame);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void RendererTerminatedCallback(nint self, nint browser, cef_termination_status_t status, int code, nint error);

        private static readonly HandlerGetter FrameHandlerEntry = GetFrameHandler;
        private static readonly HandlerGetter RequestHandlerEntry = GetRequestHandler;
        private static readonly FrameAttachedCallback AttachedEntry = OnFrameAttached;
        private static readonly FrameDetachedCallback DetachedEntry = OnFrameDetached;
        private static readonly RendererTerminatedCallback TerminatedEntry = OnRendererTerminated;
        private static readonly nint GetFrameHandlerAddress = Marshal.GetFunctionPointerForDelegate(FrameHandlerEntry);
        private static readonly nint GetRequestHandlerAddress = Marshal.GetFunctionPointerForDelegate(RequestHandlerEntry);
        private static readonly nint FrameAttachedAddress = Marshal.GetFunctionPointerForDelegate(AttachedEntry);
        private static readonly nint FrameDetachedAddress = Marshal.GetFunctionPointerForDelegate(DetachedEntry);
        private static readonly nint RendererTerminatedAddress = Marshal.GetFunctionPointerForDelegate(TerminatedEntry);
#endif
    }
}
