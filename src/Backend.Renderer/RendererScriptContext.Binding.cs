using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.IO;

namespace Backend.Renderer
{
    internal sealed unsafe partial class RendererScriptContext
    {
        private static readonly Lazy<string> BindingScript = new(() =>
        {
            using var stream = typeof(RendererScriptContext).Assembly.GetManifestResourceStream("Backend.Renderer.binding.js")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });

        private sealed record BindingRequest(CefReference Promise, bool IsBind);
        private readonly Dictionary<long, BindingRequest> bindingPromises = new();
        private readonly Dictionary<long, CefReference> callbacks = new();
        private long nextBindingId;
        private long nextCallbackId;

        private void InstallBinding(nint context, CefReference api, CefReference alias, bool useCamelCase, object?[] legacyObjects)
        {
            string code = BindingScript.Value;
            nint function = 0;
            nint error = 0;
            fixed (char* text = code)
            {
                var native = CefStrings.Borrow(text, code.Length);
                if (((cef_v8_context_t*)context)->eval_fn(context, (nint)(&native), 0, 1, (nint)(&function), (nint)(&error)) == 0)
                {
                    using var failure = error == 0 ? null : CefReference.Take(error);
                    throw new InvalidOperationException(CefRenderer.DescribeException(error));
                }
            }
            using var factory = CefReference.Take(function);
            nint factoryPointer = function;
            using var dispatch = V8Function.Create("dispatch", DispatchBinding);
            using var camelCase = V8ScriptValue.Create(useCamelCase);
            using var legacy = V8ScriptValue.Create(legacyObjects);
            foreach (var item in legacyObjects)
            {
                var descriptor = (IList<object?>)item!;
                objectCache[(string)descriptor[0]!] = descriptor;
            }
            using var processId = V8ScriptValue.Create(Environment.ProcessId);
            api.Use(target => alias.Use(secondary => dispatch.Use(bridge => camelCase.Use(camel => legacy.Use(automatic => processId.Use(pid =>
            {
                using var installed = V8Function.Call(factoryPointer, 0, stackalloc nint[] { target, secondary, bridge, camel, automatic, pid });
                return 0;
            }))))));
        }

        private nint DispatchBinding(ReadOnlySpan<nint> arguments)
        {
            if (arguments.IsEmpty) { throw new ArgumentException("A JavaScript binding operation is required."); }
            string operation = V8Function.ReadString(arguments[0]);
            if (operation is "cached" or "has" or "remove")
            {
                if (arguments.Length != 2 || ((cef_v8_value_t*)arguments[1])->is_string_fn(arguments[1]) == 0)
                {
                    throw new ArgumentException("A single bound object name is required.");
                }
                string name = V8Function.ReadString(arguments[1]);
                object? result = operation switch
                {
                    "has" => objectCache.ContainsKey(name),
                    "remove" => objectCache.Remove(name),
                    _ => objectCache.GetValueOrDefault(name)
                };
                using var native = V8ScriptValue.Create(result);
                return native.Use(pointer => { CefReference.AddRef(pointer); return pointer; });
            }
            using var frame = Reference.Use(context => CefReference.Take(((cef_v8_context_t*)context)->get_frame_fn(context)));
            if (operation is "bound" or "post" && arguments.Length == 2)
            {
                var kind = operation == "post" ? ScriptMessageKind.JavascriptMessage : ScriptMessageKind.ObjectsBound;
                nint notifications = arguments[1];
                frame.Use(pointer =>
                {
                    ScriptMessage.Send(pointer, cef_process_id_t.PID_BROWSER, kind, Address, 1,
                        list => V8ScriptValue.Write(notifications, list, ScriptMessage.HeaderSize));
                    return 0;
                });
                return 0;
            }

            bool invoke = operation == "invoke" && arguments.Length == 4;
            bool bind = operation == "bind" && arguments.Length == 2;
            if (!invoke && !bind) { throw new ArgumentException("Invalid JavaScript binding operation."); }
            long id = ++nextBindingId;
            nint value = arguments[invoke ? 3 : 1];
            string? target = invoke ? V8Function.ReadString(arguments[1]) : null;
            string? method = invoke ? V8Function.ReadString(arguments[2]) : null;
            using var promise = CefReference.Take(NativeMethods.cef_v8_value_create_promise());
            return promise.Use(result =>
            {
                bindingPromises.Add(id, new BindingRequest(CefReference.Retain(result), bind));
                try
                {
                    frame.Use(pointer =>
                    {
                        ScriptMessage.Send(pointer, cef_process_id_t.PID_BROWSER,
                            invoke ? ScriptMessageKind.Invoke : ScriptMessageKind.Bind, Address, invoke ? 4 : 2, list =>
                            {
                                ScriptMessage.WriteRequestId(list, id);
                                int index = ScriptMessage.HeaderSize + 1;
                                if (invoke)
                                {
                                    list.SetString(index++, target!);
                                    list.SetString(index++, method!);
                                    WriteScriptValue(value, list, index);
                                }
                                else
                                {
                                    V8ScriptValue.Write(value, list, index);
                                }
                            });
                        return 0;
                    });
                    CefReference.AddRef(result);
                    return result;
                }
                catch
                {
                    bindingPromises.Remove(id, out var pending);
                    pending?.Promise.Dispose();
                    throw;
                }
            });
        }

        internal void CompleteBinding(MessageList arguments)
        {
            long id = ScriptMessage.ReadRequestId(arguments);
            if (!bindingPromises.Remove(id, out var request)) { return; }
            using (request.Promise)
            {
                InContext(() => request.Promise.Use(pointer =>
                {
                    var payload = ScriptValue.Read(arguments, ScriptMessage.HeaderSize + 2);
                    bool success = arguments.Bool(ScriptMessage.HeaderSize + 1);
                    if (success && request.IsBind && payload is IList<object?> list)
                    {
                        foreach (var item in list)
                        {
                            var descriptor = (IList<object?>)item!;
                            objectCache[(string)descriptor[0]!] = descriptor;
                        }
                    }
                    using var value = V8ScriptValue.Create(new Dictionary<string, object?>
                    {
                        ["success"] = success,
                        ["value"] = payload
                    });
                    value.Use(valuePointer =>
                    {
                        CefReference.AddRef(valuePointer);
                        ((cef_v8_value_t*)pointer)->resolve_promise_fn(pointer, valuePointer);
                        return 0;
                    });
                    return 0;
                }));
            }
        }

        internal void ExecuteCallback(long id, long callbackId, MessageList payload)
        {
            Begin(id);
            try
            {
                if (!callbacks.TryGetValue(callbackId, out var callback))
                {
                    throw new InvalidOperationException($"Unable to find JavascriptCallback with Id {callbackId} for Frame {Address.FrameId}");
                }
                InContext(() =>
                {
                    var items = (IList<object?>)ScriptValue.Read(payload, ScriptMessage.HeaderSize + 2)!;
                    var values = new nint[items.Count];
                    try
                    {
                        for (int i = 0; i < values.Length; i++)
                        {
                            using var item = V8ScriptValue.Create(items[i]);
                            values[i] = item.Use(value => { CefReference.AddRef(value); return value; });
                        }
                        callback.Use(function =>
                        {
                            using var result = V8Function.Call(function, 0, values);
                            return result.Use(value =>
                            {
                                if (((cef_v8_value_t*)value)->is_promise_fn(value) != 0) { ObservePromise(value, id); }
                                else { Complete(id, true, value); }
                                return 0;
                            });
                        });
                    }
                    finally
                    {
                        foreach (nint value in values) { if (value != 0) { CefReference.Release(value); } }
                    }
                });
            }
            catch (Exception error) { Complete(id, false, error: error.Message); }
        }

        private void InContext(Action action) => Reference.Use(pointer =>
        {
            var context = (cef_v8_context_t*)pointer;
            if (context->is_valid_fn(pointer) == 0 || context->enter_fn(pointer) == 0)
            {
                throw new InvalidOperationException("Unable to Enter Context");
            }
            try { action(); }
            finally { context->exit_fn(pointer); }
            return 0;
        });

        private void WriteScriptValue(nint value, MessageList list, int index)
        {
            long previous = nextCallbackId;
            try
            {
                V8ScriptValue.Write(value, list, index, callback =>
                {
                    long id = ++nextCallbackId;
                    callbacks.Add(id, CefReference.Retain(callback));
                    return id;
                });
            }
            catch
            {
                for (long id = previous + 1; id <= nextCallbackId; id++) { ReleaseCallback(id); }
                throw;
            }
        }

        internal void ReleaseCallback(long id)
        {
            if (callbacks.Remove(id, out var callback)) { callback.Dispose(); }
        }

        private void DisposeBindings()
        {
            foreach (var callback in callbacks.Values) { callback.Dispose(); }
            foreach (var request in bindingPromises.Values) { request.Promise.Dispose(); }
            callbacks.Clear();
            bindingPromises.Clear();
        }
    }
}
