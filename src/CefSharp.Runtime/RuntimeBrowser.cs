using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Platform;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeBrowser : IBrowser
    {
        private readonly WindowsBrowserSession session;
        private readonly CefBrowser native;
        private readonly RuntimeBrowserHost host;
        private int closed;

        internal RuntimeBrowser(WindowsBrowserSession session, int identifier)
        {
            this.session = session;
            Identifier = identifier;
            native = session.GetBrowser(identifier);
            IsPopup = Read((value, pointer) => value->is_popup_fn(pointer) != 0);
            bool windowless = native.UseHost(pointer => ((cef_browser_host_t*)pointer)->is_window_rendering_disabled_fn(pointer) != 0);
            host = new RuntimeBrowserHost(this, windowless);
        }

        public int Identifier { get; }
        public bool IsDisposed => Volatile.Read(ref closed) != 0;
        public bool IsValid => !IsDisposed && Read((value, pointer) => value->is_valid_fn(pointer) != 0);
        public bool CanGoBack => Read((value, pointer) => value->can_go_back_fn(pointer) != 0);
        public bool CanGoForward => Read((value, pointer) => value->can_go_forward_fn(pointer) != 0);
        public bool IsLoading => Read((value, pointer) => value->is_loading_fn(pointer) != 0);
        public bool IsPopup { get; }
        public bool HasDocument => Read((value, pointer) => value->has_document_fn(pointer) != 0);
        public IFrame? MainFrame => Wrap(Read((value, pointer) => value->get_main_frame_fn(pointer)));
        public IFrame? FocusedFrame => Wrap(Read((value, pointer) => value->get_focused_frame_fn(pointer)));
        public IBrowserHost GetHost() => host;
        internal event Action? BrowserClosed;

        public void GoBack() => Queue(() => Read((value, pointer) => { value->go_back_fn(pointer); return 0; }));
        public void GoForward() => Queue(() => Read((value, pointer) => { value->go_forward_fn(pointer); return 0; }));
        public void Reload(bool ignoreCache) => Queue(() => Read((value, pointer) =>
        {
            if (ignoreCache) { value->reload_ignore_cache_fn(pointer); }
            else { value->reload_fn(pointer); }
            return 0;
        }));
        public void StopLoad() => Queue(() => Read((value, pointer) => { value->stop_load_fn(pointer); return 0; }));
        public void CloseBrowser(bool forceClose) => host.CloseBrowser(forceClose);
        public bool IsSame(IBrowser that) => that is RuntimeBrowser other && other.Identifier == Identifier;
        public int GetFrameCount() => Read((value, pointer) => checked((int)value->get_frame_count_fn(pointer)));
        public IFrame? GetFrameByIdentifier(string identifier) => FindFrame(identifier, false);
        public IFrame? GetFrameByName(string name) => FindFrame(name, true);
        public List<string> GetFrameIdentifiers() => throw new NotSupportedException();
        public List<string> GetFrameNames() => throw new NotSupportedException();
        public IReadOnlyCollection<IFrame> GetAllFrames() => throw new NotSupportedException();

        internal TResult UseHost<TResult>(Func<nint, TResult> operation) => native.UseHost(operation);
        internal CefContextReferences ContextReferences => session.ContextReferences;
        internal Task<ScriptEvaluation> EvaluateAsync(CefFrame frame, string script, string scriptUrl, int startLine,
            TimeSpan? timeout, bool useIife) => session.EvaluateAsync(Identifier, frame, script, scriptUrl, startLine, timeout, useIife);

        internal Task RequestClose() => session.CloseAsync(Identifier);
        internal void Closed()
        {
            Volatile.Write(ref closed, 1);
            BrowserClosed?.Invoke();
            BrowserClosed = null;
        }
        public void Dispose() => Cef.Observe(RequestClose());

        internal Task Post(Action action)
        {
            if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
            {
                action();
                return Task.CompletedTask;
            }
            return session.Post(action);
        }

        internal void Queue(Action action)
        {
            if (!IsDisposed)
            {
                Cef.Observe(Post(() =>
                {
                    if (!IsDisposed) { action(); }
                }));
            }
        }

        private IFrame? FindFrame(string text, bool byName)
        {
            return Wrap(Read((value, browser) =>
            {
                fixed (char* chars = text)
                {
                    var argument = CefStrings.Borrow(chars, text.Length);
                    return byName ? value->get_frame_by_name_fn(browser, (nint)(&argument)) :
                        value->get_frame_by_identifier_fn(browser, (nint)(&argument));
                }
            }));
        }

        private IFrame? Wrap(nint owned) => owned == 0 ? null : new RuntimeFrame(this, CefReference.Take(owned));
        private delegate T BrowserRead<T>(cef_browser_t* value, nint pointer);
        private T Read<T>(BrowserRead<T> operation) => native.Use(pointer => operation((cef_browser_t*)pointer, pointer));
    }
}
