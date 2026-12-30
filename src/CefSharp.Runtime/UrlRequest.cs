using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    /// <summary>Starts and tracks a standalone CEF URL request without a browser.</summary>
    public unsafe class UrlRequest : CefSharp.Internals.CefWrapper, IUrlRequest
    {
        internal override bool Released => native == null || native.IsDisposed;

        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~UrlRequest() => Dispose(false);

        private readonly CefReference native;
        private readonly IUrlRequestClient client;
        private RuntimeResponse? responseView;

        // CEF releases its callback before the caller's queued completion work may run.
        private sealed class Callbacks(UrlRequest owner)
        {
            internal UrlRequest Owner { get; } = owner;
        }

        /// <summary>Starts a URL request in the global request context.</summary>
        /// <param name="request">The P/Invoke request to send.</param>
        /// <param name="client">The recipient of request callbacks.</param>
        public UrlRequest(IRequest request, IUrlRequestClient client) : this(request, client, null) { }

        /// <summary>Starts a URL request in the specified context.</summary>
        /// <param name="request">The P/Invoke request to send.</param>
        /// <param name="client">The recipient of progress, data, authentication and completion callbacks.</param>
        /// <param name="context">The request context, or <see langword="null"/> to use the global context.</param>
        /// <remarks>Access the URL request on the thread that created it.</remarks>
        /// <exception cref="InvalidOperationException">CEF rejected the request.</exception>
        public UrlRequest(IRequest request, IUrlRequestClient client, IRequestContext? context)
            : this(request, client, context, 0) { }

        internal UrlRequest(IRequest request, IUrlRequestClient client, IRequestContext? context, nint frame)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            var source = request.UnWrap() as Request ?? throw new ArgumentException("Expected a CEF request.", nameof(request));
            using var scope = RequestContext.Acquire(context);
            using var callbacks = CefReference.Take(CefCallbackObject.Create<cef_urlrequest_client_t>(new Callbacks(this)));
            native = callbacks.Use(pointer =>
            {
                var handler = (cef_urlrequest_client_t*)pointer;
                handler->on_request_complete = Marshal.GetFunctionPointerForDelegate(Complete);
                handler->on_download_progress = Marshal.GetFunctionPointerForDelegate(Download);
                handler->on_upload_progress = Marshal.GetFunctionPointerForDelegate(Upload);
                handler->on_download_data = Marshal.GetFunctionPointerForDelegate(Data);
                handler->get_auth_credentials = Marshal.GetFunctionPointerForDelegate(Auth);
                nint Create(nint current)
                {
                    nint input = source.Transfer();
                    CefReference.AddRef(pointer);
                    if (frame != 0) { return ((cef_frame_t*)frame)->create_urlrequest_fn(frame, input, pointer); }
                    if (current != 0) { CefReference.AddRef(current); }
                    return NativeMethods.cef_urlrequest_create(input, pointer, current);
                }
                nint result = scope == null ? Create(0) : scope.Use(Create);
                if (result == 0) { throw new InvalidOperationException("CEF rejected the URL request."); }
                return CefReference.Take(result);
            });
        }

        /// <summary>Gets whether CEF served the response from its cache.</summary>
        public virtual bool ResponseWasCached => native.Use(p => ((cef_urlrequest_t*)p)->response_was_cached_fn(p) != 0);

        /// <summary>Gets the current status of the URL request.</summary>
        /// <exception cref="NullReferenceException">The request has been released.</exception>
        public virtual UrlRequestStatus RequestStatus =>
            native.TryUse(p => (UrlRequestStatus)((cef_urlrequest_t*)p)->get_request_status_fn(p), out var status)
                ? status
                : throw new NullReferenceException(); // Match the C++/CLI wrapper after disposal.

        /// <summary>Gets the response when available. Disposing the URL request also disposes its current response wrapper.</summary>
        public virtual IResponse? Response => native.Use(p =>
        {
            if (responseView != null && !responseView.IsDisposed) { return responseView; }
            nint response = ((cef_urlrequest_t*)p)->get_response_fn(p);
            if (response == 0) { return null; }
            try { return responseView = new RuntimeResponse(response); }
            finally { CefReference.Release(response); }
        });

        /// <summary>Releases the response wrapper and this instance's native URL request reference.</summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>Releases the response and native URL request.</summary>
        /// <param name="disposing">Whether disposal was explicitly requested.</param>
        protected virtual void Dispose(bool disposing)
        {
            _disposed = true;
            if (native == null) { return; }
            if (disposing) { responseView?.Dispose(); }
            native.Dispose();
        }

        private delegate void Completion(nint self, nint request);
        private delegate void Progress(nint self, nint request, long current, long total);
        private delegate void Chunk(nint self, nint request, nint data, nuint length);
        private delegate int Credentials(nint self, int proxy, nint host, int port, nint realm, nint scheme, nint callback);

        private static void Notify(nint self, nint request, Action<UrlRequest> action)
        {
            try
            {
                CefCallbackObject.Invoke<Callbacks, int>(self, "URL request", request, state =>
                {
                    if (!state.Owner.native.IsDisposed) { action(state.Owner); }
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(request); }
        }

        private static readonly Completion Complete = (self, request) =>
            Notify(self, request, state => state.client.OnRequestComplete(state));
        private static readonly Progress Download = (self, request, current, total) =>
            Notify(self, request, state => state.client.OnDownloadProgress(state, current, total));
        private static readonly Progress Upload = (self, request, current, total) =>
            Notify(self, request, state => state.client.OnUploadProgress(state, current, total));
        private static readonly Chunk Data = (self, request, data, length) =>
            Notify(self, request, state =>
            {
                var buffer = new byte[checked((int)length)];
                Marshal.Copy(data, buffer, 0, buffer.Length);
                using var stream = new MemoryStream(buffer, writable: false);
                state.client.OnDownloadData(state, stream);
            });
        private static readonly Credentials Auth = (self, proxy, host, port, realm, scheme, callback) =>
        {
            var response = new Authentication(CefReference.Take(callback));
            int handled = CefCallbackObject.Invoke<Callbacks, int>(self, "URL request authentication", 0, state =>
                state.Owner.client.GetAuthCredentials(proxy != 0, CefStrings.Read((cef_string_utf16_t*)host), port,
                    CefStrings.Read((cef_string_utf16_t*)realm), CefStrings.Read((cef_string_utf16_t*)scheme), response) ? 1 : 0, 0);
            if (handled == 0) { response.Dispose(); }
            return handled;
        };

        internal sealed class Authentication(CefReference reference) : IAuthCallback
        {
            private CefReference? pending = reference;
            public bool IsDisposed => Volatile.Read(ref pending) == null;
            public void Dispose() => Interlocked.Exchange(ref pending, null)?.Dispose();
            private CefReference Take() => Interlocked.Exchange(ref pending, null)
                ?? throw new ObjectDisposedException(nameof(IAuthCallback));

            public void Continue(string username, string password)
            {
                using var callback = Take();
                callback.Use(p =>
                {
                    MessageHeaders.WithString(username, user => MessageHeaders.WithString(password,
                        secret => ((cef_auth_callback_t*)p)->cont_fn(p, user, secret)));
                    return 0;
                });
            }
            public void Cancel()
            {
                using var callback = Take();
                callback.Use(p => { ((cef_auth_callback_t*)p)->cancel_fn(p); return 0; });
            }
        }
    }
}
