using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Callback;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeDevToolsRegistration : IRegistration
    {
        private readonly RuntimeBrowser browser;
        private CefReference? registration;

        private RuntimeDevToolsRegistration(RuntimeBrowser browser, CefReference registration)
        {
            this.browser = browser;
            this.registration = registration;
            browser.BrowserClosed += Dispose;
        }

        internal static RuntimeDevToolsRegistration Register(RuntimeBrowser browser, IDevToolsMessageObserver observer)
        {
            if (observer == null) { throw new ArgumentNullException(nameof(observer)); }
            using var callbacks = CefReference.Take(CefCallbackObject.Create<cef_dev_tools_message_observer_t>(new Callbacks(browser, observer)));
            return browser.UseHost(host => callbacks.Use(pointer =>
            {
                var native = (cef_dev_tools_message_observer_t*)pointer;
                native->on_dev_tools_message = Marshal.GetFunctionPointerForDelegate(Message);
                native->on_dev_tools_method_result = Marshal.GetFunctionPointerForDelegate(MethodResult);
                native->on_dev_tools_event = Marshal.GetFunctionPointerForDelegate(Event);
                native->on_dev_tools_agent_attached = Marshal.GetFunctionPointerForDelegate(Attached);
                native->on_dev_tools_agent_detached = Marshal.GetFunctionPointerForDelegate(Detached);
                CefReference.AddRef(pointer);
                nint handle = ((cef_browser_host_t*)host)->add_dev_tools_message_observer_fn(host, pointer);
                if (handle == 0) { throw new InvalidOperationException("CEF did not register the DevTools observer."); }
                return new RuntimeDevToolsRegistration(browser, CefReference.Take(handle));
            }));
        }

        public void Dispose()
        {
            var handle = Interlocked.Exchange(ref registration, null);
            if (handle != null)
            {
                browser.BrowserClosed -= Dispose;
                handle.Dispose();
            }
        }

        private sealed class Callbacks(RuntimeBrowser browser, IDevToolsMessageObserver observer)
        {
            internal RuntimeBrowser Browser { get; } = browser;
            internal IDevToolsMessageObserver Observer { get; } = observer;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MessageHandler(nint self, nint browser, nint data, nuint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ResultHandler(nint self, nint browser, int id, int success, nint data, nuint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void EventHandler(nint self, nint browser, nint name, nint data, nuint size);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void AgentHandler(nint self, nint browser);

        private static readonly MessageHandler Message = (self, browser, data, size) =>
            Invoke(self, browser, "on_dev_tools_message", state =>
            {
                using var stream = Read(data, size);
                return state.Observer.OnDevToolsMessage(state.Browser, stream) ? 1 : 0;
            });

        private static readonly ResultHandler MethodResult = (self, browser, id, success, data, size) =>
            Invoke(self, browser, "on_dev_tools_method_result", state =>
            {
                using var stream = Read(data, size);
                state.Observer.OnDevToolsMethodResult(state.Browser, id, success != 0, stream);
                return 0;
            });

        private static readonly EventHandler Event = (self, browser, name, data, size) =>
            Invoke(self, browser, "on_dev_tools_event", state =>
            {
                using var stream = Read(data, size);
                state.Observer.OnDevToolsEvent(state.Browser, CefStrings.Read((cef_string_utf16_t*)name), stream);
                return 0;
            });

        private static readonly AgentHandler Attached = (self, browser) =>
            Invoke(self, browser, "on_dev_tools_agent_attached", state =>
            {
                state.Observer.OnDevToolsAgentAttached(state.Browser);
                return 0;
            });

        private static readonly AgentHandler Detached = (self, browser) =>
            Invoke(self, browser, "on_dev_tools_agent_detached", state =>
            {
                state.Observer.OnDevToolsAgentDetached(state.Browser);
                return 0;
            });

        private static Stream Read(nint data, nuint size)
        {
            var bytes = new byte[checked((int)size)];
            if (bytes.Length > 0) { Marshal.Copy(data, bytes, 0, bytes.Length); }
            return new MemoryStream(bytes, writable: false);
        }

        private static int Invoke(nint self, nint browser, string name, Func<Callbacks, int> callback)
        {
            try { return CefCallbackObject.Invoke(self, name, browser, callback, 0); }
            finally { CefReference.Release(browser); }
        }
    }
}
