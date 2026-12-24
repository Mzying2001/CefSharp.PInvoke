using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Renderer
{
    internal sealed unsafe class CefRenderer(Action? initialized, Action<nint, nint, nint, bool>? contextChanged)
    {
        private readonly Action? webKit = initialized;
        private readonly Action<nint, nint, nint, bool>? notify = contextChanged;
        private readonly Dictionary<(int Browser, string Frame), RendererScriptContext> contexts = new();
        private sealed class BrowserBinding(BindingSettings settings)
        {
            internal BindingSettings Settings { get; set; } = settings;
            internal Dictionary<string, object?> Cache { get; } = new(StringComparer.Ordinal);
            internal int LiveBrowsers { get; set; }
        }

        private readonly Dictionary<int, BrowserBinding> bindings = new();

        internal static CefReference CreateHandler(Action? initialized, Action<nint, nint, nint, bool>? contextChanged)
        {
            nint handler = CefCallbackObject.Create<cef_render_process_handler_t>(new CefRenderer(initialized, contextChanged));
            var callbacks = (cef_render_process_handler_t*)handler;
#if CEF_WINDOWS
            if (initialized != null)
                callbacks->on_web_kit_initialized = (nint)(delegate* unmanaged[Stdcall]<nint, void>)&OnWebKitInitialized;
            callbacks->on_browser_created = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&OnBrowserCreated;
            callbacks->on_context_created =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&OnContextCreated;
            callbacks->on_uncaught_exception =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, nint, void>)&OnUncaughtException;
            callbacks->on_focused_node_changed =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&OnFocusedNode;
            callbacks->on_context_released =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&OnContextReleased;
            callbacks->on_process_message_received =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, cef_process_id_t, nint, int>)&OnMessage;
            callbacks->on_browser_destroyed = (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&OnBrowserDestroyed;
#else
            if (initialized != null)
                callbacks->on_web_kit_initialized = (nint)(delegate* unmanaged[Cdecl]<nint, void>)&OnWebKitInitialized;
            callbacks->on_browser_created = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnBrowserCreated;
            callbacks->on_context_created =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnContextCreated;
            callbacks->on_uncaught_exception =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, void>)&OnUncaughtException;
            callbacks->on_focused_node_changed =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnFocusedNode;
            callbacks->on_context_released =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnContextReleased;
            callbacks->on_process_message_received =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, cef_process_id_t, nint, int>)&OnMessage;
            callbacks->on_browser_destroyed = (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnBrowserDestroyed;
#endif
            return CefReference.Take(handler);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnWebKitInitialized(nint self) =>
            CefCallbackObject.Invoke<CefRenderer, int>(self, "on_web_kit_initialized", 0, state =>
            {
                CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                state.webKit?.Invoke();
                return 0;
            }, 0);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnBrowserCreated(nint self, nint browser, nint extraInfo)
        {
            try
            {
                CefCallbackObject.Invoke<CefRenderer, int>(self, "on_browser_created", browser, state =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                    int id = CefBrowser.Identifier(browser);
                    if (!state.bindings.TryGetValue(id, out var binding))
                    {
                        binding = new BrowserBinding(BindingSettings.ReadExtraInfo(extraInfo));
                        state.bindings.Add(id, binding);
                    }
                    else if (extraInfo != 0)
                    {
                        // CEF may announce the same browser again when replacing its document.
                        binding.Settings = BindingSettings.ReadExtraInfo(extraInfo);
                    }
                    binding.LiveBrowsers++;
                    return 0;
                }, 0);
            }
            finally
            {
                if (extraInfo != 0) { CefReference.Release(extraInfo); }
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnUncaughtException(nint self, nint browser, nint frame, nint context, nint error, nint trace)
        {
            try
            {
                CefCallbackObject.Invoke<CefRenderer, int>(self, "on_uncaught_exception", browser, state =>
                {
                    if (!state.contexts.TryGetValue((CefBrowser.Identifier(browser), FrameId(frame)), out var current) ||
                        !current.Reference.Use(pointer =>
                        {
                            CefReference.AddRef(context);
                            return ((cef_v8_context_t*)pointer)->is_same_fn(pointer, context) != 0;
                        })) { return 0; }
                    int count = trace == 0 ? 0 : ((cef_v8_stack_trace_t*)trace)->get_frame_count_fn(trace);
                    ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.UncaughtException,
                        current.Address, checked(1 + 4 * count), list =>
                        {
                            int index = ScriptMessage.HeaderSize;
                            list.SetString(index++, CefStrings.TakeUserFree(((cef_v8_exception_t*)error)->get_message_fn(error)) ?? "");
                            for (int i = 0; i < count; i++)
                            {
                                nint item = ((cef_v8_stack_trace_t*)trace)->get_frame_fn(trace, i);
                                using var owned = CefReference.Take(item);
                                var entry = (cef_v8_stack_frame_t*)item;
                                list.SetString(index++, CefStrings.TakeUserFree(entry->get_function_name_fn(item)) ?? "");
                                list.SetInt(index++, entry->get_line_number_fn(item));
                                list.SetInt(index++, entry->get_column_fn(item));
                                list.SetString(index++, CefStrings.TakeUserFree(entry->get_script_name_or_source_url_fn(item)) ?? "");
                            }
                        });
                    return 0;
                }, 0);
            }
            finally
            {
                if (trace != 0) { CefReference.Release(trace); }
                CefReference.Release(error);
                CefReference.Release(context);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnFocusedNode(nint self, nint browser, nint frame, nint node)
        {
            try
            {
                CefCallbackObject.Invoke<CefRenderer, int>(self, "on_focused_node_changed", browser, state =>
                {
                    int id = CefBrowser.Identifier(browser);
                    if (!state.bindings.TryGetValue(id, out var binding) || !binding.Settings.FocusedNodeChanged ||
                        !state.contexts.TryGetValue((id, FrameId(frame)), out var context)) { return 0; }
                    using var attributes = new CefStringContainer(CefStringContainerKind.Map);
                    var element = (cef_domnode_t*)node;
                    string tag = string.Empty;
                    if (node != 0 && element->is_element_fn(node) != 0)
                    {
                        tag = CefStrings.TakeUserFree(element->get_element_tag_name_fn(node)) ?? string.Empty;
                        element->get_element_attributes_fn(node, attributes.Handle);
                    }
                    int count = attributes.Count;
                    ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.FocusedNode, context.Address,
                        checked(1 + count * 2), list =>
                        {
                            int index = ScriptMessage.HeaderSize;
                            list.SetString(index++, tag);
                            for (int i = 0; i < count; i++)
                            {
                                cef_string_utf16_t key = default;
                                NativeMethods.cef_string_map_key(attributes.Handle, (nuint)i, (nint)(&key));
                                list.SetString(index++, CefStrings.TakeOutput(&key));
                                list.SetString(index++, attributes.GetValue(i));
                            }
                        });
                    return 0;
                }, 0);
            }
            finally
            {
                if (node != 0) { CefReference.Release(node); }
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnContextCreated(nint self, nint browser, nint frame, nint context)
        {
            try
            {
                CefCallbackObject.Invoke<CefRenderer, int>(self, "on_context_created", browser, state =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                    int browserId = CefBrowser.Identifier(browser);
                    var nativeFrame = (cef_frame_t*)frame;
                    nint mainWorld = nativeFrame->get_v8_context_fn(frame);
                    if (mainWorld == 0) { return 0; }
                    using var mainWorldReference = CefReference.Take(mainWorld);
                    CefReference.AddRef(context);
                    if (((cef_v8_context_t*)mainWorld)->is_same_fn(mainWorld, context) == 0) { return 0; }
                    string frameId = FrameId(frame);
                    var key = (browserId, frameId);
                    if (state.contexts.Remove(key, out var previous))
                    {
                        previous.Dispose();
                    }
                    var generation = Guid.NewGuid();
                    if (!state.bindings.TryGetValue(browserId, out var binding))
                    {
                        binding = new BrowserBinding(BindingSettings.Default);
                        state.bindings.Add(browserId, binding);
                    }
                    var scriptContext = new RendererScriptContext(new ScriptContext(browserId, frameId, generation),
                        CefReference.Retain(context), binding.Cache);
                    state.contexts.Add(key, scriptContext);
                    string url = CefStrings.TakeUserFree(nativeFrame->get_url_fn(frame)) ?? string.Empty;
                    scriptContext.InstallApi(context, url, binding.Settings);
                    ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.ContextCreated, scriptContext.Address);
                    if (nativeFrame->is_main_fn(frame) != 0)
                    {
                        using var message = RendererReadyMessage.Create(RendererReadyMessage.Version, Environment.ProcessId,
                            browserId, frameId);
                        message.Use(pointer =>
                        {
                            CefReference.AddRef(pointer);
                            nativeFrame->send_process_message_fn(frame, cef_process_id_t.PID_BROWSER, pointer);
                            return 0;
                        });
                    }
                    state.notify?.Invoke(browser, frame, context, true);
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(context);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnContextReleased(nint self, nint browser, nint frame, nint context)
        {
            try
            {
                CefCallbackObject.Invoke<CefRenderer, int>(self, "on_context_released", browser, state =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                    int browserId = CefBrowser.Identifier(browser);
                    string frameId = FrameId(frame);
                    var key = (browserId, frameId);
                    if (state.contexts.TryGetValue(key, out var current) && current.Reference.Use(pointer =>
                    {
                        CefReference.AddRef(context);
                        return ((cef_v8_context_t*)pointer)->is_same_fn(pointer, context) != 0;
                    }))
                    {
                        state.contexts.Remove(key);
                        current.Dispose();
                        ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.ContextReleased,
                            current.Address);
                        state.notify?.Invoke(browser, frame, context, false);
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(context);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnBrowserDestroyed(nint self, nint browser)
        {
            try
            {
                CefCallbackObject.Invoke<CefRenderer, int>(self, "on_browser_destroyed", browser, state =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                    int id = CefBrowser.Identifier(browser);
                    // A new renderer-side browser can coexist with its predecessor under the same ID.
                    // OnContextReleased retires the old frames. The last browser releases the shared state.
                    if (state.bindings.TryGetValue(id, out var binding) && --binding.LiveBrowsers > 0) { return 0; }
                    state.bindings.Remove(id);
                    var remaining = new List<(int Browser, string Frame)>();
                    foreach (var context in state.contexts)
                    {
                        if (context.Key.Browser == id)
                        {
                            remaining.Add(context.Key);
                            context.Value.Dispose();
                        }
                    }
                    foreach (var key in remaining) { state.contexts.Remove(key); }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(browser);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static int OnMessage(nint self, nint browser, nint frame, cef_process_id_t source, nint message)
        {
            try
            {
                return CefCallbackObject.Invoke<CefRenderer, int>(self, "on_process_message_received", browser, state =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                    return source == cef_process_id_t.PID_BROWSER && ScriptMessage.TryRead(browser, frame, message,
                        (kind, context, arguments) => state.Receive(frame, kind, context, arguments)) ? 1 : 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(message);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        private void Receive(nint frame, ScriptMessageKind kind, ScriptContext address, MessageList arguments)
        {
            if (kind == ScriptMessageKind.RefreshContext && arguments.Count == ScriptMessage.HeaderSize)
            {
                if (contexts.TryGetValue((address.BrowserId, address.FrameId), out var current))
                {
                    ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.ContextCreated,
                        current.Address);
                }
                return;
            }
            if (kind == ScriptMessageKind.Cancel && arguments.Count == ScriptMessage.HeaderSize + 1)
            {
                if (FindContext(address, out var current)) { current.Cancel(ScriptMessage.ReadRequestId(arguments)); }
                return;
            }
            switch (kind)
            {
                case ScriptMessageKind.BindingResult when arguments.Count == ScriptMessage.HeaderSize + 3:
                    if (FindContext(address, out var binding)) { binding.CompleteBinding(arguments); }
                    return;
                case ScriptMessageKind.ExecuteCallback when arguments.Count == ScriptMessage.HeaderSize + 3:
                    long request = ScriptMessage.ReadRequestId(arguments);
                    if (FindContext(address, out var callback))
                    {
                        callback.ExecuteCallback(request, ScriptMessage.ReadId(arguments, ScriptMessage.HeaderSize + 1), arguments);
                    }
                    else
                    {
                        RendererScriptContext.SendResult(frame, address, request, false, "The JavaScript context is no longer available.");
                    }
                    return;
                case ScriptMessageKind.ReleaseCallback when arguments.Count == ScriptMessage.HeaderSize + 1:
                    if (FindContext(address, out var released)) { released.ReleaseCallback(ScriptMessage.ReadRequestId(arguments)); }
                    return;
            }
            if (kind != ScriptMessageKind.Evaluate || arguments.Count != ScriptMessage.HeaderSize + 4)
            {
                throw new InvalidOperationException("Invalid CEF script evaluation request.");
            }
            long requestId = ScriptMessage.ReadRequestId(arguments);
            string script = arguments.String(ScriptMessage.HeaderSize + 1);
            string scriptUrl = arguments.String(ScriptMessage.HeaderSize + 2);
            int startLine = arguments.Int(ScriptMessage.HeaderSize + 3);
            Evaluate(frame, address, requestId, script, scriptUrl, startLine);
        }

        private bool FindContext(ScriptContext address, out RendererScriptContext current) =>
            contexts.TryGetValue((address.BrowserId, address.FrameId), out current!) &&
            current.Address.Generation == address.Generation;

        private void Evaluate(nint frame, ScriptContext address, long requestId, string script, string scriptUrl, int startLine)
        {
            if (((cef_frame_t*)frame)->is_valid_fn(frame) == 0 || !FindContext(address, out var current))
            {
                RendererScriptContext.SendResult(frame, address, requestId, false, "The JavaScript context is no longer available.");
                return;
            }
            current.Begin(requestId);
            try
            {
                current.Reference.Use(pointer =>
                {
                    EvaluateInContext(current, pointer, requestId, script, scriptUrl, startLine);
                    return 0;
                });
            }
            catch (Exception error)
            {
                current.Complete(requestId, false, error: error.Message);
            }
        }

        private static void EvaluateInContext(RendererScriptContext current, nint pointer, long requestId,
            string script, string scriptUrl, int startLine)
        {
            var context = (cef_v8_context_t*)pointer;
            if (context->is_valid_fn(pointer) == 0 || context->enter_fn(pointer) == 0)
            {
                current.Complete(requestId, false, error: "Unable to Enter Context");
                return;
            }
            nint result = 0;
            nint exception = 0;
            try
            {
                fixed (char* code = script, resource = scriptUrl)
                {
                    var nativeScript = CefStrings.Borrow(code, script.Length);
                    var nativeUrl = CefStrings.Borrow(resource, scriptUrl.Length);
                    bool success = context->eval_fn(pointer, (nint)(&nativeScript), (nint)(&nativeUrl), startLine,
                        (nint)(&result), (nint)(&exception)) != 0;
                    if (!success)
                    {
                        current.Complete(requestId, false, error: DescribeException(exception));
                    }
                    else if (result != 0 && ((cef_v8_value_t*)result)->is_promise_fn(result) != 0)
                    {
                        current.ObservePromise(result, requestId);
                    }
                    else if (result == 0 || ((cef_v8_value_t*)result)->is_string_fn(result) == 0 ||
                        V8Function.ReadString(result) != "CefSharpDefEvalScriptRes")
                    {
                        current.Complete(requestId, true, result);
                    }
                }
            }
            finally
            {
                if (result != 0) { CefReference.Release(result); }
                if (exception != 0) { CefReference.Release(exception); }
                context->exit_fn(pointer);
            }
        }

        internal static string DescribeException(nint pointer)
        {
            if (pointer == 0)
            {
                return "Exception occured but the Cef V8 exception is null";
            }
            var exception = (cef_v8_exception_t*)pointer;
            string? message = CefStrings.TakeUserFree(exception->get_message_fn(pointer));
            string? resource = CefStrings.TakeUserFree(exception->get_script_resource_name_fn(pointer));
            return FormattableString.Invariant(
                $"{message}\n@ {resource}:{exception->get_line_number_fn(pointer)}:{exception->get_start_column_fn(pointer)}");
        }

        private static string FrameId(nint frame) => RendererReadyMessage.FrameIdentifier(frame) ??
            throw new InvalidOperationException("The CEF renderer frame has no identifier.");
    }
}
