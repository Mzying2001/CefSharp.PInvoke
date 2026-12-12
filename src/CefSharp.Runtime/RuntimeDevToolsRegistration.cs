using Backend.Cef;
using CefSharp.Callback;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed class RuntimeDevToolsRegistration : IRegistration
    {
        private readonly RuntimeBrowser browser;
        private readonly RuntimeBrowserHost host;
        private readonly IDevToolsMessageObserver observer;
        private readonly HashSet<int>? pending;
        private CefReference? registration;

        internal RuntimeDevToolsRegistration(RuntimeBrowser browser, RuntimeBrowserHost host, IDevToolsMessageObserver observer)
        {
            this.browser = browser;
            this.host = host;
            this.observer = observer ?? throw new ArgumentNullException(nameof(observer));
            // The official client lives in the facade, which depends on this Runtime.
            if (observer.GetType().FullName == "CefSharp.DevTools.DevToolsClient") { pending = new HashSet<int>(); }
            registration = browser.UseHost(native => CefDevTools.Register(native, OnResult, OnDetached, OnEvent, OnAttached, OnMessage));
            if (pending != null) { host.DevToolsSubmitted += OnSubmitted; }
            browser.BrowserClosed += OnClosed;
        }

        public void Dispose()
        {
            var native = Interlocked.Exchange(ref registration, null);
            if (native != null)
            {
                host.DevToolsSubmitted -= OnSubmitted;
                browser.BrowserClosed -= OnClosed;
                native.Dispose();
            }
        }

        private void OnSubmitted(int id) => pending!.Add(id);

        private void OnClosed()
        {
            try { FinishPending("The browser closed before the DevTools command returned."); }
            finally { Dispose(); }
        }

        private void OnDetached()
        {
            FinishPending("The DevTools agent detached before the command returned.");
            observer.OnDevToolsAgentDetached(browser);
        }

        // The official DevToolsClient completes queued Tasks through the method-result callback.
        private void FinishPending(string message)
        {
            if (pending == null || pending.Count == 0) { return; }
            var ids = new int[pending.Count];
            pending.CopyTo(ids);
            pending.Clear();
            var json = Encoding.UTF8.GetBytes("{\"code\":-32000,\"message\":\"" + message + "\"}");
            foreach (int id in ids)
            {
                try
                {
                    using var stream = new MemoryStream(json, writable: false);
                    observer.OnDevToolsMethodResult(browser, id, false, stream);
                }
                catch (Exception error) { CefCallbackObject.Report("complete DevTools command", id, error); }
            }
        }

        private bool OnMessage(nint data, int size)
        {
            using var stream = Copy(data, size);
            return observer.OnDevToolsMessage(browser, stream);
        }

        private void OnResult(int id, bool success, nint data, int size)
        {
            pending?.Remove(id);
            using var stream = Copy(data, size);
            observer.OnDevToolsMethodResult(browser, id, success, stream);
        }

        private void OnEvent(string name, nint data, int size)
        {
            using var stream = Copy(data, size);
            observer.OnDevToolsEvent(browser, name, stream);
        }

        private void OnAttached() => observer.OnDevToolsAgentAttached(browser);

        private static Stream Copy(nint data, int size)
        {
            var bytes = new byte[size];
            if (size != 0) { Marshal.Copy(data, bytes, 0, size); }
            return new MemoryStream(bytes, writable: false);
        }
    }
}
