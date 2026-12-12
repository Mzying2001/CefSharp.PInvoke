using Backend.Cef.Interop;
using System;
using System.Threading;

namespace Backend.Cef
{
    internal sealed unsafe class CefBrowser : IDisposable
    {
        private readonly CefReference reference;
        private int closing;
        private int nextDevToolsMessageId;

        private CefBrowser(CefReference reference)
        {
            this.reference = reference;
        }

        internal static CefBrowser Retain(nint borrowed) => new CefBrowser(CefReference.Retain(borrowed));

        internal static int Identifier(nint browser) => ((cef_browser_t*)browser)->get_identifier_fn(browser);

        internal event Action? Closed;
        internal bool IsClosing => Volatile.Read(ref closing) != 0;
        internal int NextDevToolsMessageId() => Interlocked.Increment(ref nextDevToolsMessageId);

        internal TResult Use<TResult>(Func<nint, TResult> operation) => reference.Use(operation);

        internal TResult UseHost<TResult>(Func<nint, TResult> operation) => reference.Use(pointer =>
        {
            var browser = (cef_browser_t*)pointer;
            nint host = browser->get_host_fn(pointer);
            if (host == 0)
            {
                throw new InvalidOperationException("The CEF browser host is unavailable.");
            }
            using var ownedHost = CefReference.Take(host);
            return operation(host);
        });

        internal CefFrame? GetMainFrame() => reference.Use(pointer =>
        {
            var browser = (cef_browser_t*)pointer;
            if (browser->is_valid_fn(pointer) == 0)
            {
                return null;
            }
            nint frame = browser->get_main_frame_fn(pointer);
            return frame == 0 ? null : new CefFrame(CefReference.Take(frame));
        });

        internal CefFrame? GetFrame(string id) => reference.Use(pointer =>
        {
            fixed (char* text = id)
            {
                var identifier = CefStrings.Borrow(text, id.Length);
                nint frame = ((cef_browser_t*)pointer)->get_frame_by_identifier_fn(pointer, (nint)(&identifier));
                return frame == 0 ? null : new CefFrame(CefReference.Take(frame));
            }
        });

        // CEF UI thread. The host returned by get_host is an owned reference.
        internal static void StartDownload(nint host, string url)
        {
            fixed (char* text = url)
            {
                var native = CefStrings.Borrow(text, url.Length);
                ((cef_browser_host_t*)host)->start_download_fn(host, (nint)(&native));
            }
        }

        internal void Close() => reference.TryUse(pointer =>
        {
            var browser = (cef_browser_t*)pointer;
            nint host = browser->get_host_fn(pointer);
            if (host != 0)
            {
                using var ownedHost = CefReference.Take(host);
                Volatile.Write(ref closing, 1);
                ((cef_browser_host_t*)host)->close_browser_fn(host, 1);
            }
            return 0;
        }, out _);

        public void Dispose()
        {
            try
            {
                Closed?.Invoke();
            }
            finally
            {
                Closed = null;
                reference.Dispose();
            }
        }
    }

    internal sealed unsafe class CefFrame : IDisposable
    {
        private readonly CefReference reference;

        internal CefFrame(CefReference reference)
        {
            this.reference = reference;
        }

        internal TResult Use<TResult>(Func<nint, TResult> operation) => reference.Use(operation);

        internal bool TryGetIdentifier(out string? identifier)
        {
            identifier = reference.Use(pointer =>
            {
                var frame = (cef_frame_t*)pointer;
                return frame->is_valid_fn(pointer) == 0 ? null :
                    CefStrings.TakeUserFree(frame->get_identifier_fn(pointer));
            });
            return identifier != null;
        }

        internal void Load(string url) => reference.Use(pointer =>
        {
            var frame = (cef_frame_t*)pointer;
            if (frame->is_valid_fn(pointer) == 0)
            {
                throw new InvalidOperationException("The CEF frame is no longer valid.");
            }
            fixed (char* text = url)
            {
                var nativeUrl = CefStrings.Borrow(text, url.Length);
                frame->load_url_fn(pointer, (nint)(&nativeUrl));
            }
            return 0;
        });

        public void Dispose() => reference.Dispose();
    }
}
