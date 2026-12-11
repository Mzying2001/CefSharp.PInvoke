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
    internal sealed unsafe class CefRenderer
    {
        private readonly Dictionary<(int Browser, string Frame), RendererScriptContext> contexts = new();

        internal static CefReference CreateHandler()
        {
            nint handler = CefCallbackObject.Create<cef_render_process_handler_t>(new CefRenderer());
            var callbacks = (cef_render_process_handler_t*)handler;
#if CEF_WINDOWS
            callbacks->on_context_created =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&OnContextCreated;
            callbacks->on_context_released =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&OnContextReleased;
            callbacks->on_process_message_received =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, cef_process_id_t, nint, int>)&OnMessage;
            callbacks->on_browser_destroyed = (nint)(delegate* unmanaged[Stdcall]<nint, nint, void>)&OnBrowserDestroyed;
#else
            callbacks->on_context_created =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnContextCreated;
            callbacks->on_context_released =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnContextReleased;
            callbacks->on_process_message_received =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, cef_process_id_t, nint, int>)&OnMessage;
            callbacks->on_browser_destroyed = (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OnBrowserDestroyed;
#endif
            return CefReference.Take(handler);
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
                    string frameId = FrameId(frame);
                    var key = (browserId, frameId);
                    if (state.contexts.Remove(key, out var previous))
                    {
                        previous.Dispose();
                    }
                    var generation = Guid.NewGuid();
                    var scriptContext = new RendererScriptContext(new ScriptContext(browserId, frameId, generation), CefReference.Retain(context));
                    state.contexts.Add(key, scriptContext);
                    scriptContext.InstallPromiseHandler(context);
                    ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.ContextCreated,
                        new ScriptContext(browserId, frameId, generation));
                    var mainFrame = (cef_frame_t*)frame;
                    if (mainFrame->is_main_fn(frame) != 0)
                    {
                        using var message = RendererReadyMessage.Create(RendererReadyMessage.Version, Environment.ProcessId,
                            browserId, frameId);
                        message.Use(pointer =>
                        {
                            CefReference.AddRef(pointer);
                            mainFrame->send_process_message_fn(frame, cef_process_id_t.PID_BROWSER, pointer);
                            return 0;
                        });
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

        private static string DescribeException(nint pointer)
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
