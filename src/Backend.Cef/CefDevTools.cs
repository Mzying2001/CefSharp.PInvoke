using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Backend.Cef
{
    internal static unsafe class CefDevTools
    {
        internal delegate void ResultHandler(int id, bool success, nint json, int length);
        internal delegate void EventHandler(string name, nint json, int length);
        internal delegate bool MessageHandler(nint json, int length);

        private sealed class Callbacks(ResultHandler result, Action detached, EventHandler? @event, Action? attached, MessageHandler? message)
        {
            internal ResultHandler Result { get; } = result;
            internal Action Detached { get; } = detached;
            internal EventHandler? Event { get; } = @event;
            internal Action? Attached { get; } = attached;
            internal MessageHandler? Message { get; } = message;
        }

        internal static bool IsOnUiThread => NativeMethods.cef_currently_on(cef_thread_id_t.TID_UI) != 0;

        internal static bool Send(nint host, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            fixed (byte* data = bytes)
            {
                return ((cef_browser_host_t*)host)->send_dev_tools_message_fn(host, (nint)data, (nuint)bytes.Length) != 0;
            }
        }

        internal static CefReference? ParseArguments(string? json)
        {
            if (json == null || json.Length == 0) { return null; }
            fixed (char* chars = json)
            {
                var text = CefStrings.Borrow(chars, json.Length);
                nint value = NativeMethods.cef_parse_json((nint)(&text), cef_json_parser_options_t.JSON_PARSER_RFC);
                if (value != 0)
                {
                    using var parsed = CefReference.Take(value);
                    nint dictionary = ((cef_value_t*)value)->get_dictionary_fn(value);
                    if (dictionary != 0) { return CefReference.Take(dictionary); }
                }
            }
            throw new Exception("Unable to parse paramsAsJson with CefParseJSON method");
        }

        internal static int Execute(nint host, int id, string? method, CefReference? arguments)
        {
            method ??= string.Empty;
            fixed (char* chars = method)
            {
                var name = CefStrings.Borrow(chars, method.Length);
                nint text = (nint)(&name);
                var native = (cef_browser_host_t*)host;
                return arguments == null ? native->execute_dev_tools_method_fn(host, id, text, 0) :
                    arguments.Use(dictionary =>
                    {
                        CefReference.AddRef(dictionary);
                        return native->execute_dev_tools_method_fn(host, id, text, dictionary);
                    });
            }
        }

        internal static CefReference Register(nint host, ResultHandler result, Action detached,
            EventHandler? @event = null, Action? attached = null, MessageHandler? message = null)
        {
            nint pointer = CefCallbackObject.Create<cef_dev_tools_message_observer_t>(new Callbacks(result, detached, @event, attached, message));
            using var callbacks = CefReference.Take(pointer);
            var observer = (cef_dev_tools_message_observer_t*)pointer;
            observer->on_dev_tools_method_result = Marshal.GetFunctionPointerForDelegate(OnResult);
            observer->on_dev_tools_agent_detached = Marshal.GetFunctionPointerForDelegate(OnDetached);
            if (@event != null) { observer->on_dev_tools_event = Marshal.GetFunctionPointerForDelegate(OnEvent); }
            if (attached != null) { observer->on_dev_tools_agent_attached = Marshal.GetFunctionPointerForDelegate(OnAttached); }
            if (message != null) { observer->on_dev_tools_message = Marshal.GetFunctionPointerForDelegate(OnMessage); }
            CefReference.AddRef(pointer);
            nint native = ((cef_browser_host_t*)host)->add_dev_tools_message_observer_fn(host, pointer);
            return native != 0 ? CefReference.Take(native) : throw new InvalidOperationException("CEF did not register the DevTools observer.");
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void ResultCallback(nint self, nint browser, int id, int success, nint data, nuint size);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void EventCallback(nint self, nint browser, nint name, nint data, nuint size);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void AgentCallback(nint self, nint browser);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int MessageCallback(nint self, nint browser, nint data, nuint size);

        private static readonly ResultCallback OnResult = (self, browser, id, success, data, size) =>
            Invoke(self, browser, "on_dev_tools_method_result", state =>
            {
                state.Result(id, success != 0, data, checked((int)size));
                return 0;
            });
        private static readonly EventCallback OnEvent = (self, browser, name, data, size) =>
            Invoke(self, browser, "on_dev_tools_event", state =>
            {
                state.Event!(CefStrings.Read((cef_string_utf16_t*)name), data, checked((int)size));
                return 0;
            });
        private static readonly AgentCallback OnAttached = (self, browser) =>
            Invoke(self, browser, "on_dev_tools_agent_attached", state => { state.Attached!(); return 0; });
        private static readonly AgentCallback OnDetached = (self, browser) =>
            Invoke(self, browser, "on_dev_tools_agent_detached", state => { state.Detached(); return 0; });
        private static readonly MessageCallback OnMessage = (self, browser, data, size) =>
            Invoke(self, browser, "on_dev_tools_message", state => state.Message!(data, checked((int)size)) ? 1 : 0);

        private static int Invoke(nint self, nint browser, string name, Func<Callbacks, int> callback)
        {
            try { return CefCallbackObject.Invoke(self, name, browser, callback, 0); }
            finally { CefReference.Release(browser); }
        }
    }
}
