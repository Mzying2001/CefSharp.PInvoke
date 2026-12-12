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

        private sealed class RequestCallbacks(Action<nint, cef_termination_status_t, int, string>? terminated,
            CefGetResourceRequestHandler? resource, CefBeforeBrowse? beforeBrowse)
        {
            internal Action<nint, cef_termination_status_t, int, string>? Terminated { get; } = terminated;
            internal CefGetResourceRequestHandler? Resource { get; } = resource;
            internal CefBeforeBrowse? BeforeBrowse { get; } = beforeBrowse;
        }

        private static nint CreateRequestHandler(Action<nint, cef_termination_status_t, int, string>? callback,
            CefGetResourceRequestHandler? resource, CefBeforeBrowse? beforeBrowse)
        {
            nint pointer = CefCallbackObject.Create<cef_request_handler_t>(new RequestCallbacks(callback, resource, beforeBrowse));
            var handler = (cef_request_handler_t*)pointer;
            if (callback != null) { handler->on_render_process_terminated = RendererTerminatedAddress; }
            if (resource != null) { handler->get_resource_request_handler = Marshal.GetFunctionPointerForDelegate(ResourceHandlerEntry); }
            if (beforeBrowse != null) { handler->on_before_browse = Marshal.GetFunctionPointerForDelegate(BeforeBrowseEntry); }
            return pointer;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint ResourceHandlerCallback(nint self, nint browser, nint frame, nint request, int navigation,
            int download, nint initiator, nint disableDefault);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int BeforeBrowseCallback(nint self, nint browser, nint frame, nint request, int userGesture, int redirect);

        private static readonly ResourceHandlerCallback ResourceHandlerEntry = (self, browser, frame, request, navigation, download, initiator, disableDefault) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RequestCallbacks, nint>(self, "get_resource_request_handler", browser, state =>
                {
                    bool disable = *(int*)disableDefault != 0;
                    nint result = state.Resource!(browser, frame, request, navigation != 0, download != 0,
                        CefStrings.Read((cef_string_utf16_t*)initiator), ref disable);
                    *(int*)disableDefault = disable ? 1 : 0;
                    return result;
                }, 0);
            }
            finally { ReleaseRequestArguments(browser, frame, request); }
        };

        private static readonly BeforeBrowseCallback BeforeBrowseEntry = (self, browser, frame, request, gesture, redirect) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RequestCallbacks, int>(self, "on_before_browse", browser,
                    state => state.BeforeBrowse!(browser, frame, request, gesture != 0, redirect != 0) ? 1 : 0, 0);
            }
            finally { ReleaseRequestArguments(browser, frame, request); }
        };

        internal static void ReleaseRequestArguments(nint browser, nint frame, nint request)
        {
            if (request != 0) { CefReference.Release(request); }
            if (frame != 0) { CefReference.Release(frame); }
            if (browser != 0) { CefReference.Release(browser); }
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
                CefCallbackObject.Invoke<RequestCallbacks, int>(
                    self, "on_render_process_terminated", browser, callbacks =>
                    {
                        CefThreads.Require(cef_thread_id_t.TID_UI);
                        callbacks.Terminated!(browser, status, code, CefStrings.Read((cef_string_utf16_t*)error));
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
