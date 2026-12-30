using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeResourceRequest(IWebBrowser? webBrowser, IResourceRequestHandler resourceHandler,
        Func<nint, IBrowser?>? browserLookup) : IDisposable
    {
        private readonly IWebBrowser? control = webBrowser;
        private readonly IResourceRequestHandler handler = resourceHandler;
        private RequestContinuation? pending;

        internal static nint Select(IWebBrowser? control, IRequestHandler? browserHandler,
            IResourceRequestHandlerFactory? factory, Func<nint, IBrowser?>? browserLookup,
            nint browser, nint frame, nint request, bool navigation, bool download, string initiator, ref bool disable)
        {
            if (browserHandler == null && factory?.HasHandlers != true) { return 0; }
            using var args = new RequestCallbackArguments(browser, frame, request, browserLookup?.Invoke(browser));
            var handler = browserHandler?.GetResourceRequestHandler(control, args.Browser, args.Frame, args.Request,
                navigation, download, initiator, ref disable);
            if (handler == null && factory?.HasHandlers == true)
            {
                handler = factory.GetResourceRequestHandler(control, args.Browser, args.Frame, args.Request,
                    navigation, download, initiator, ref disable);
            }
            return Create(control, handler, browserLookup);
        }

        internal static bool Browse(IWebBrowser? control, IRequestHandler? handler, Func<nint, IBrowser?>? browserLookup,
            nint browser, nint frame, nint request, bool gesture, bool redirect)
        {
            if (handler == null) { return false; }
            using var args = new RequestCallbackArguments(browser, frame, request, browserLookup?.Invoke(browser));
            return handler.OnBeforeBrowse(control, args.Browser, args.Frame, args.Request, gesture, redirect);
        }

        internal static nint Create(IWebBrowser? control, IResourceRequestHandler? handler, Func<nint, IBrowser?>? browserLookup = null)
        {
            if (handler == null) { return 0; }
            nint pointer = CefCallbackObject.Create<cef_resource_request_handler_t>(new RuntimeResourceRequest(control, handler, browserLookup));
            var native = (cef_resource_request_handler_t*)pointer;
            native->get_cookie_access_filter = Marshal.GetFunctionPointerForDelegate(CookieFilter);
            native->on_before_resource_load = Marshal.GetFunctionPointerForDelegate(BeforeLoad);
            native->get_resource_handler = Marshal.GetFunctionPointerForDelegate(GetResource);
            native->on_resource_redirect = Marshal.GetFunctionPointerForDelegate(Redirect);
            native->on_resource_response = Marshal.GetFunctionPointerForDelegate(Response);
            native->get_resource_response_filter = Marshal.GetFunctionPointerForDelegate(ResponseFilter);
            native->on_resource_load_complete = Marshal.GetFunctionPointerForDelegate(LoadComplete);
            native->on_protocol_execution = Marshal.GetFunctionPointerForDelegate(Protocol);
            return pointer;
        }

        private RequestCallbackArguments Arguments(nint browser, nint frame, nint request) =>
            new RequestCallbackArguments(browser, frame, request, browserLookup?.Invoke(browser));

        private cef_return_value_t Before(nint browser, nint frame, nint request, nint callback)
        {
            var args = Arguments(browser, frame, request);
            var next = new RequestContinuation(callback, args);
            Interlocked.Exchange(ref pending, next)?.Dispose();
            try
            {
                var result = handler.OnBeforeResourceLoad(control, args.Browser, args.Frame, args.Request, next);
                if (result == CefReturnValue.ContinueAsync) { return cef_return_value_t.RV_CONTINUE_ASYNC; }
                ClearPending();
                return result == CefReturnValue.Continue ? cef_return_value_t.RV_CONTINUE : cef_return_value_t.RV_CANCEL;
            }
            catch
            {
                ClearPending();
                throw;
            }
        }

        private void ClearPending() => Interlocked.Exchange(ref pending, null)?.Dispose();

        public void Dispose()
        {
            ClearPending();
            handler.Dispose();
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate cef_return_value_t BeforeLoadCallback(nint self, nint browser, nint frame, nint request, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void RedirectCallback(nint self, nint browser, nint frame, nint request, nint response, nint newUrl);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ResponseCallback(nint self, nint browser, nint frame, nint request, nint response);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint FilterCallback(nint self, nint browser, nint frame, nint request, nint response);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint CookieFilterCallback(nint self, nint browser, nint frame, nint request);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int SendCookieCallback(nint self, nint browser, nint frame, nint request, nint cookie);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int SaveCookieCallback(nint self, nint browser, nint frame, nint request, nint response, nint cookie);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int InitFilterCallback(nint self);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate cef_response_filter_status_t FilterDataCallback(nint self, nint input, nuint inputSize, nint read,
            nint output, nuint outputSize, nint written);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void LoadCompleteCallback(nint self, nint browser, nint frame, nint request, nint response,
            cef_urlrequest_status_t status, long received);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ProtocolCallback(nint self, nint browser, nint frame, nint request, nint allow);

        private static readonly BeforeLoadCallback BeforeLoad = (self, browser, frame, request, callback) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RuntimeResourceRequest, cef_return_value_t>(self, "on_before_resource_load", browser,
                    state => state.Before(browser, frame, request, callback), cef_return_value_t.RV_CANCEL);
            }
            finally
            {
                CefReference.Release(callback);
                CefClient.ReleaseRequestArguments(browser, frame, request);
            }
        };

        private static readonly RedirectCallback Redirect = (self, browser, frame, request, response, newUrl) =>
            WithResponse(self, "on_resource_redirect", browser, frame, request, response, (state, args, result) =>
            {
                string original = CefStrings.Read((cef_string_utf16_t*)newUrl);
                string changed = original;
                state.handler.OnResourceRedirect(state.control, args.Browser, args.Frame, args.Request, result, ref changed);
                if (changed != original)
                {
                    CefStrings.CopyTo(changed ?? string.Empty, (cef_string_utf16_t*)newUrl);
                }
                return 0;
            });

        private static readonly ResponseCallback Response = (self, browser, frame, request, response) =>
            WithResponse(self, "on_resource_response", browser, frame, request, response, (state, args, result) =>
                state.handler.OnResourceResponse(state.control, args.Browser, args.Frame, args.Request, result) ? 1 : 0);

        private static readonly CookieFilterCallback GetResource = (self, browser, frame, request) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RuntimeResourceRequest, nint>(self, "get_resource_handler", browser, state =>
                {
                    using var args = state.Arguments(browser, frame, request);
                    return RuntimeResourceHandler.Create(state.handler.GetResourceHandler(state.control, args.Browser, args.Frame, args.Request));
                }, 0);
            }
            finally { CefClient.ReleaseRequestArguments(browser, frame, request); }
        };

        private static readonly CookieFilterCallback CookieFilter = (self, browser, frame, request) =>
        {
            try
            {
                return CefCallbackObject.Invoke<RuntimeResourceRequest, nint>(self, "get_cookie_access_filter", browser, state =>
                {
                    using var args = state.Arguments(browser, frame, request);
                    var filter = state.handler.GetCookieAccessFilter(state.control, args.Browser, args.Frame, args.Request);
                    if (filter == null) { return 0; }
                    nint pointer = CefCallbackObject.Create<cef_cookie_access_filter_t>(new CookieFilterState(state, filter));
                    var native = (cef_cookie_access_filter_t*)pointer;
                    native->can_send_cookie = Marshal.GetFunctionPointerForDelegate(SendCookie!);
                    native->can_save_cookie = Marshal.GetFunctionPointerForDelegate(SaveCookie!);
                    return pointer;
                }, 0);
            }
            finally { CefClient.ReleaseRequestArguments(browser, frame, request); }
        };

        private sealed class CookieFilterState(RuntimeResourceRequest owner, ICookieAccessFilter filter)
        {
            internal RuntimeResourceRequest Owner { get; } = owner;
            internal ICookieAccessFilter Filter { get; } = filter;
        }

        private static readonly SendCookieCallback SendCookie = (self, browser, frame, request, cookie) =>
            CheckCookie(self, browser, frame, request, 0, cookie);

        private static readonly SaveCookieCallback SaveCookie = (self, browser, frame, request, response, cookie) =>
            CheckCookie(self, browser, frame, request, response, cookie);

        private static int CheckCookie(nint self, nint browser, nint frame, nint request, nint response, nint cookie)
        {
            try
            {
                return CefCallbackObject.Invoke<CookieFilterState, int>(self, "cookie_access_filter", browser, state =>
                {
                    using var args = state.Owner.Arguments(browser, frame, request);
                    using var result = response != 0 ? new RuntimeResponse(response) : null;
                    var value = RuntimeCookieManager.ReadCookie((cef_cookie_t*)cookie);
                    bool allowed = result == null
                        ? state.Filter.CanSendCookie(state.Owner.control, args.Browser, args.Frame, args.Request, value)
                        : state.Filter.CanSaveCookie(state.Owner.control, args.Browser, args.Frame, args.Request, result, value);
                    return allowed ? 1 : 0;
                }, 0);
            }
            finally
            {
                if (response != 0) { CefReference.Release(response); }
                CefClient.ReleaseRequestArguments(browser, frame, request);
            }
        }

        private static readonly FilterCallback ResponseFilter = (self, browser, frame, request, response) =>
            WithResponse(self, "get_resource_response_filter", browser, frame, request, response, (state, args, result) =>
            {
                var filter = state.handler.GetResourceResponseFilter(state.control, args.Browser, args.Frame, args.Request, result);
                if (filter == null) { return 0; }
                nint pointer = CefCallbackObject.Create<cef_response_filter_t>(filter);
                var native = (cef_response_filter_t*)pointer;
                native->init_filter = Marshal.GetFunctionPointerForDelegate(InitFilter!);
                native->filter = Marshal.GetFunctionPointerForDelegate(FilterData!);
                return pointer;
            });

        private static readonly InitFilterCallback InitFilter = self =>
            CefCallbackObject.Invoke<IResponseFilter, int>(self, "init_response_filter", 0, filter => filter.InitFilter() ? 1 : 0, 0);

        private static readonly FilterDataCallback FilterData = (self, input, inputSize, read, output, outputSize, written) =>
            CefCallbackObject.Invoke<IResponseFilter, cef_response_filter_status_t>(self, "filter_response", 0, filter =>
            {
                using var source = input == 0 ? null : new UnmanagedMemoryStream((byte*)input, checked((long)inputSize));
                using var target = new UnmanagedMemoryStream((byte*)output, checked((long)outputSize), checked((long)outputSize),
                    FileAccess.Write);
                var status = filter.Filter(source, out long consumed, target, out long produced);
                if (consumed < 0 || (ulong)consumed > inputSize || produced < 0 || (ulong)produced > outputSize)
                {
                    return cef_response_filter_status_t.RESPONSE_FILTER_ERROR;
                }
                *(nuint*)read = (nuint)consumed;
                *(nuint*)written = (nuint)produced;
                return (cef_response_filter_status_t)status;
            }, cef_response_filter_status_t.RESPONSE_FILTER_ERROR);

        private static readonly LoadCompleteCallback LoadComplete = (self, browser, frame, request, response, status, received) =>
            WithResponse(self, "on_resource_load_complete", browser, frame, request, response, (state, args, result) =>
            {
                state.ClearPending();
                state.handler.OnResourceLoadComplete(state.control, args.Browser, args.Frame, args.Request,
                    result, (UrlRequestStatus)status, received);
                return 0;
            });

        private static readonly ProtocolCallback Protocol = (self, browser, frame, request, allow) =>
        {
            try
            {
                *(int*)allow = CefCallbackObject.Invoke<RuntimeResourceRequest, int>(self, "on_protocol_execution", browser, state =>
                {
                    using var args = state.Arguments(browser, frame, request);
                    return state.handler.OnProtocolExecution(state.control, args.Browser, args.Frame, args.Request) ? 1 : 0;
                }, 0);
            }
            finally { CefClient.ReleaseRequestArguments(browser, frame, request); }
        };

        private static T WithResponse<T>(nint self, string callback, nint browser, nint frame, nint request, nint response,
            Func<RuntimeResourceRequest, RequestCallbackArguments, RuntimeResponse?, T> invoke)
        {
            try
            {
                return CefCallbackObject.Invoke<RuntimeResourceRequest, T>(self, callback, browser, state =>
                {
                    using var args = state.Arguments(browser, frame, request);
                    using var result = response != 0 ? new RuntimeResponse(response) : null;
                    return invoke(state, args, result);
                }, default!);
            }
            finally
            {
                if (response != 0) { CefReference.Release(response); }
                CefClient.ReleaseRequestArguments(browser, frame, request);
            }
        }
    }

    internal sealed unsafe class RequestContinuation(nint borrowed, IDisposable? retained = null) : IRequestCallback, ICallback
    {
        private CefReference? reference = CefReference.Retain(borrowed);
        public bool IsDisposed => Volatile.Read(ref reference) == null;
        public void Continue() => Continue(true);
        public void Cancel() => Continue(false);
        public void Continue(bool allow) => Finish(allow);
        public void Dispose() => Finish(null);

        private void Finish(bool? allow)
        {
            using var callback = Interlocked.Exchange(ref reference, null);
            if (callback == null)
            {
                ObjectDisposedException.ThrowIf(allow.HasValue, this);
                return;
            }
            try
            {
                if (allow.HasValue)
                {
                    callback.Use(self =>
                    {
                        var native = (cef_callback_t*)self;
                        if (allow.Value) { native->cont_fn(self); }
                        else { native->cancel_fn(self); }
                        return 0;
                    });
                }
            }
            finally { retained?.Dispose(); }
        }
    }
}
