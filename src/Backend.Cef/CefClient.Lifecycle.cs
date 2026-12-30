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
        private sealed record FrameCallbacks(Action<nint, nint, bool>? Connection, CefFrameEvent? Event);

        private static nint CreateFrameHandler(Action<nint, nint, bool>? callback, CefFrameEvent? frameEvent)
        {
            nint pointer = CefCallbackObject.Create<cef_frame_handler_t>(new FrameCallbacks(callback, frameEvent));
            var handler = (cef_frame_handler_t*)pointer;
            handler->on_frame_created = FrameCreatedAddress;
            handler->on_main_frame_changed = MainChangedAddress;
            handler->on_frame_attached = FrameAttachedAddress;
            handler->on_frame_detached = FrameDetachedAddress;
            return pointer;
        }

        private sealed class RequestCallbacks(Action<nint, cef_termination_status_t, int, string>? terminated,
            CefGetResourceRequestHandler? resource, CefBeforeBrowse? beforeBrowse, CefPageCallbacks? page)
        {
            internal Action<nint, cef_termination_status_t, int, string>? Terminated { get; } = terminated;
            internal CefGetResourceRequestHandler? Resource { get; } = resource;
            internal CefPageCallbacks? Page { get; } = page;
            internal CefBeforeBrowse? BeforeBrowse { get; } = beforeBrowse;
        }

        private static nint CreateRequestHandler(Action<nint, cef_termination_status_t, int, string>? callback,
            CefGetResourceRequestHandler? resource, CefBeforeBrowse? beforeBrowse, CefPageCallbacks? page)
        {
            nint pointer = CefCallbackObject.Create<cef_request_handler_t>(new RequestCallbacks(callback, resource, beforeBrowse, page));
            var handler = (cef_request_handler_t*)pointer;
            if (page?.RenderViewReady != null) { handler->on_render_view_ready = Marshal.GetFunctionPointerForDelegate(RenderReadyEntry); }
            if (page?.DocumentAvailable != null) { handler->on_document_available_in_main_frame = Marshal.GetFunctionPointerForDelegate(DocumentEntry); }
            if (page?.OpenFromTab != null) { handler->on_open_urlfrom_tab = Marshal.GetFunctionPointerForDelegate(OpenFromTabEntry); }
            if (page?.CertificateError != null) { handler->on_certificate_error = Marshal.GetFunctionPointerForDelegate(CertificateEntry); }
            if (page?.SelectCertificate != null) { handler->on_select_client_certificate = Marshal.GetFunctionPointerForDelegate(SelectEntry); }
            if (page?.Credentials != null) { handler->get_auth_credentials = Marshal.GetFunctionPointerForDelegate(CredentialsEntry); }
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

        private delegate void BrowserNotification(nint self, nint browser);
        private delegate int OpenFromTabCallback(nint self, nint browser, nint frame, nint url, int disposition, int gesture);

        private static readonly BrowserNotification RenderReadyEntry = (self, browser) => NotifyPage(self, browser, true);
        private static readonly BrowserNotification DocumentEntry = (self, browser) => NotifyPage(self, browser, false);

        private static void NotifyPage(nint self, nint browser, bool ready)
        {
            try
            {
                CefCallbackObject.Invoke<RequestCallbacks, int>(self, ready ? "on_render_view_ready" : "on_document_available_in_main_frame",
                    browser, state =>
                    {
                        var page = state.Page!;
                        (ready ? page.RenderViewReady : page.DocumentAvailable)?.Invoke(browser);
                        return 0;
                    }, 0);
            }
            finally { CefReference.Release(browser); }
        }

        private static readonly OpenFromTabCallback OpenFromTabEntry = (self, browser, frame, url, disposition, gesture) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RequestCallbacks, int>(self, "on_open_urlfrom_tab", browser,
                    state => state.Page!.OpenFromTab!(browser, frame, CefStrings.Read((cef_string_utf16_t*)url),
                        disposition, gesture != 0) ? 1 : 0, 0);
            }
            finally { ReleaseRequestArguments(browser, frame, 0); }
        };

        private delegate int CertificateCallback(nint self, nint browser, int error, nint url, nint info, nint callback);
        private delegate int SelectCallback(nint self, nint browser, int proxy, nint host, int port, nuint count, nint certificates, nint callback);
        private delegate int CredentialsCallback(nint self, nint browser, nint origin, int proxy, nint host, int port, nint realm, nint scheme, nint callback);

        private static readonly CertificateCallback CertificateEntry = (self, browser, error, url, info, callback) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RequestCallbacks, int>(self, "on_certificate_error", browser,
                    state => state.Page!.CertificateError!(browser, error, CefStrings.Read((cef_string_utf16_t*)url), info, callback) ? 1 : 0, 0);
            }
            finally { ReleaseRequestArguments(browser, info, callback); }
        };

        private static readonly SelectCallback SelectEntry = (self, browser, proxy, host, port, count, certificates, callback) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RequestCallbacks, int>(self, "on_select_client_certificate", browser,
                    state => state.Page!.SelectCertificate!(browser, proxy != 0, CefStrings.Read((cef_string_utf16_t*)host),
                        port, count, certificates, callback) ? 1 : 0, 0);
            }
            finally
            {
                for (nuint i = 0; i < count; ++i) { CefReference.Release(((nint*)certificates)[i]); }
                ReleaseRequestArguments(browser, 0, callback);
            }
        };

        private static readonly CredentialsCallback CredentialsEntry = (self, browser, origin, proxy, host, port, realm, scheme, callback) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RequestCallbacks, int>(self, "get_auth_credentials", browser,
                    state => state.Page!.Credentials!(browser, CefStrings.Read((cef_string_utf16_t*)origin), proxy != 0,
                        CefStrings.Read((cef_string_utf16_t*)host), port, CefStrings.Read((cef_string_utf16_t*)realm),
                        CefStrings.Read((cef_string_utf16_t*)scheme), callback) ? 1 : 0, 0);
            }
            finally { ReleaseRequestArguments(browser, 0, callback); }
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
            DeliverFrame(self, browser, FrameEventKind.Attached, frame, reattached: reattached != 0);
        private static void OnFrameDetached(nint self, nint browser, nint frame) =>
            DeliverFrame(self, browser, FrameEventKind.Detached, frame);

        private static void DeliverFrame(nint self, nint browser, FrameEventKind kind, nint frame, nint next = 0, bool reattached = false)
        {
            try
            {
                CefCallbackObject.Invoke<FrameCallbacks, int>(self, "frame connection", browser, callbacks =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_UI);
                    if (reattached || kind == FrameEventKind.Detached)
                    {
                        callbacks.Connection?.Invoke(browser, frame, reattached);
                    }
                    callbacks.Event?.Invoke(browser, kind, frame, next, reattached);
                    return 0;
                }, 0);
            }
            finally
            {
                if (next != 0) { CefReference.Release(next); }
                if (frame != 0) { CefReference.Release(frame); }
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

#if CEF_WINDOWS
        private static nint GetFrameHandlerAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetFrameHandlerEntry;
        private static nint GetRequestHandlerAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetRequestHandlerEntry;
        private static nint FrameAttachedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int, void>)&FrameAttachedEntry;
        private static nint FrameDetachedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&FrameDetachedEntry;
        private static nint FrameCreatedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&FrameCreatedEntry;
        private static nint MainChangedAddress => (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&MainChangedEntry;
        private static nint RendererTerminatedAddress =>
            (nint)(delegate* unmanaged[Stdcall]<nint, nint, cef_termination_status_t, int, nint, void>)&RendererTerminatedEntry;
#else
        private static nint GetFrameHandlerAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetFrameHandlerEntry;
        private static nint GetRequestHandlerAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetRequestHandlerEntry;
        private static nint FrameAttachedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int, void>)&FrameAttachedEntry;
        private static nint FrameDetachedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&FrameDetachedEntry;
        private static nint FrameCreatedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&FrameCreatedEntry;
        private static nint MainChangedAddress => (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&MainChangedEntry;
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
        private static void FrameCreatedEntry(nint self, nint browser, nint frame) =>
            DeliverFrame(self, browser, FrameEventKind.Created, frame);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void MainChangedEntry(nint self, nint browser, nint previous, nint next) =>
            DeliverFrame(self, browser, FrameEventKind.MainChanged, previous, next);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void FrameDetachedEntry(nint self, nint browser, nint frame) => OnFrameDetached(self, browser, frame);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void RendererTerminatedEntry(nint self, nint browser, cef_termination_status_t status, int code, nint error) =>
            OnRendererTerminated(self, browser, status, code, error);
    }
}
