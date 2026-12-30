using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;

namespace CefSharp.Core
{
    // Browser and frame arguments supplied by CEF are valid for the duration of the request callback.
    internal sealed unsafe class RequestBrowserView(nint borrowed) : IBrowser
    {
        private readonly CefReference native = CefReference.Retain(borrowed);

        public int Identifier => Read((value, self) => value->get_identifier_fn(self));
        public bool IsDisposed => native.IsDisposed;
        public bool IsValid => !IsDisposed && Read((value, self) => value->is_valid_fn(self) != 0);
        public bool IsPopup => Read((value, self) => value->is_popup_fn(self) != 0);
        public bool IsLoading => Read((value, self) => value->is_loading_fn(self) != 0);
        public bool HasDocument => Read((value, self) => value->has_document_fn(self) != 0);
        public bool CanGoBack => Read((value, self) => value->can_go_back_fn(self) != 0);
        public bool CanGoForward => Read((value, self) => value->can_go_forward_fn(self) != 0);
        public IFrame? MainFrame => Wrap(Read((value, self) => value->get_main_frame_fn(self)));
        public IFrame? FocusedFrame => Wrap(Read((value, self) => value->get_focused_frame_fn(self)));
        public int GetFrameCount() => Read((value, self) => checked((int)value->get_frame_count_fn(self)));
        public bool IsSame(IBrowser that) => that != null && Identifier == that.Identifier;
        public IFrame? GetFrameByIdentifier(string identifier) => Wrap(Read((value, self) =>
            MessageHeaders.WithString(identifier, id => value->get_frame_by_identifier_fn(self, id))));
        public IFrame? GetFrameByName(string name) => Wrap(Read((value, self) =>
            MessageHeaders.WithString(name, text => value->get_frame_by_name_fn(self, text))));
        public void GoBack() => Read((value, self) => { value->go_back_fn(self); return 0; });
        public void GoForward() => Read((value, self) => { value->go_forward_fn(self); return 0; });
        public void Reload(bool ignoreCache) => Read((value, self) =>
        {
            if (ignoreCache) { value->reload_ignore_cache_fn(self); }
            else { value->reload_fn(self); }
            return 0;
        });
        public void StopLoad() => Read((value, self) => { value->stop_load_fn(self); return 0; });
        public void CloseBrowser(bool forceClose) => Read((value, self) =>
        {
            nint host = value->get_host_fn(self);
            if (host != 0)
            {
                using var owned = CefReference.Take(host);
                ((cef_browser_host_t*)host)->close_browser_fn(host, forceClose ? 1 : 0);
            }
            return 0;
        });
        public IBrowserHost GetHost() => RuntimeBrowser.Find(Identifier)?.GetHost() ??
            throw new InvalidOperationException("The CEF browser host is unavailable.");
        public List<string> GetFrameIdentifiers() => Read((value, self) => BrowserFrames.List(value, self, false));
        public List<string> GetFrameNames() => Read((value, self) => BrowserFrames.List(value, self, true));
        public IReadOnlyCollection<IFrame> GetAllFrames() => BrowserFrames.All(this);
        public void Dispose() => native.Dispose();

        private RuntimeFrame? Wrap(nint pointer) => pointer == 0 ? null : new RuntimeFrame(this, CefReference.Take(pointer));
        private delegate T Reader<T>(cef_browser_t* value, nint self);
        private T Read<T>(Reader<T> read) => native.Use(self => read((cef_browser_t*)self, self));
    }

    internal sealed class RequestCallbackArguments : IDisposable
    {
        private readonly RequestBrowserView? scopedBrowser;

        internal RequestCallbackArguments(nint browser, nint frame, nint request, IBrowser? existingBrowser = null)
        {
            Browser = existingBrowser ?? (scopedBrowser = browser != 0 ? new RequestBrowserView(browser) : null);
            Frame = frame != 0 ? new RuntimeFrame(Browser!, CefReference.Retain(frame)) : null;
            Request = new Request(request);
        }

        internal IBrowser? Browser { get; }
        internal IFrame? Frame { get; }
        internal Request Request { get; }

        public void Dispose()
        {
            Request.Dispose();
            Frame?.Dispose();
            scopedBrowser?.Dispose();
        }
    }
}
