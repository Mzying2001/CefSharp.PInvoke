using Backend.Cef;
using System;
using System.Threading;

namespace CefSharp.Core
{
    // An asynchronous handler may reply from a worker thread while the UI thread closes its browser.
    internal abstract class RuntimeContinuation(nint pointer) : IDisposable
    {
        private CefReference? reference = CefReference.Take(pointer);
        private RuntimeBrowser? browser;

        public bool IsDisposed => Volatile.Read(ref reference) == null;

        internal void Attach(RuntimeBrowser target)
        {
            browser = target;
            target.BrowserClosed += Dispose;
            if (target.IsDisposed) { Dispose(); }
        }

        private CefReference? Take()
        {
            var owned = Interlocked.Exchange(ref reference, null);
            if (owned != null && browser != null)
            {
                browser.BrowserClosed -= Dispose;
                browser = null;
            }
            return owned;
        }

        public void Dispose() => Take()?.Dispose();

        protected void Complete(Action<nint> action)
        {
            using var owned = Take() ?? throw new ObjectDisposedException(GetType().Name);
            owned.Use(p => { action(p); return 0; });
        }
    }

    public sealed partial class ManagedCefBrowserAdapter
    {
        private sealed record Interaction(ManagedCefBrowserAdapter Adapter);
        private IWebBrowser Control => control;

        private static int DispatchInteraction(nint self, nint browser, string name,
            Func<IWebBrowser, RuntimeBrowser, bool> dispatch, RuntimeContinuation? continuation = null)
        {
            using var owned = CefReference.Take(browser);
            int handled = CefCallbackObject.Invoke<Interaction, int>(self, name, browser, state =>
            {
                var adapter = state.Adapter;
                if (adapter.IsDisposed || adapter.FindBrowser(browser) is not RuntimeBrowser target) { return 0; }
                continuation?.Attach(target);
                return dispatch(adapter.Control, target) ? 1 : 0;
            }, 0);
            if (handled == 0) { continuation?.Dispose(); }
            return handled;
        }
    }
}
