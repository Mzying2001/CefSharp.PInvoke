using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;

namespace Backend.Renderer
{
    internal sealed unsafe partial class RendererScriptContext(ScriptContext address, CefReference reference,
        Dictionary<string, object?> objectCache) : IDisposable
    {
        private readonly HashSet<long> evaluations = new();
        internal ScriptContext Address { get; } = address;
        internal CefReference Reference { get; } = reference;

        internal void InstallApi(nint context, string url, BindingSettings settings)
        {
            if (!settings.Allows(url)) { return; }
            using var global = CefReference.Take(((cef_v8_context_t*)context)->get_global_fn(context));
            bool defaultNames = string.IsNullOrEmpty(settings.Name);
            string globalName = defaultNames ? "cefSharp" : settings.Name;
            using var api = AddApi(globalName);
            using var alias = defaultNames ? AddApi("CefSharp") : V8ScriptValue.Create(null);
            InstallBinding(context, api, alias, char.IsLower(globalName[0]), settings.LegacyObjects);

            CefReference AddApi(string name)
            {
                var value = CefReference.Take(NativeMethods.cef_v8_value_create_object(0, 0));
                try
                {
                    string member = char.IsLower(name[0]) ? "sendEvalScriptResponse" : "SendEvalScriptResponse";
                    using var handler = V8Function.Create(member, ReceivePromiseResult);
                    value.Use(pointer => { V8Function.Set(pointer, member, handler); return 0; });
                    global.Use(pointer => { V8Function.Set(pointer, name, value, readOnly: true); return 0; });
                    return value;
                }
                catch { value.Dispose(); throw; }
            }
        }

        internal void Begin(long id) => evaluations.Add(id);
        internal void Cancel(long id) => evaluations.Remove(id);

        internal void ObservePromise(nint promise, long id)
        {
            using var then = V8Function.Get(promise, "then");
            using var resolve = V8Function.Create("resolve", arguments =>
            {
                Complete(id, true, arguments.IsEmpty ? 0 : arguments[0]);
                return 0;
            });
            using var reject = V8Function.Create("reject", arguments =>
            {
                Complete(id, false, arguments.IsEmpty ? 0 : arguments[0]);
                return 0;
            });
            then.Use(function => resolve.Use(success => reject.Use(failure =>
            {
                using var chained = V8Function.Call(function, promise, stackalloc nint[] { success, failure });
                return 0;
            })));
        }

        private nint ReceivePromiseResult(ReadOnlySpan<nint> arguments)
        {
            if (arguments.Length < 3)
            {
                throw new ArgumentException("Must specify a callback Id and then/catch.");
            }
            nint idValue = arguments[0];
            double number = ((cef_v8_value_t*)idValue)->get_double_value_fn(idValue);
            if (number <= 0 || number > 9007199254740991d || number != Math.Truncate(number))
            {
                throw new ArgumentException("Invalid callback Id");
            }
            Complete((long)number, ((cef_v8_value_t*)arguments[1])->get_bool_value_fn(arguments[1]) != 0, arguments[2]);
            return 0;
        }

        internal void Complete(long id, bool success, nint value = 0, string? error = null)
        {
            if (!evaluations.Remove(id)) { return; }
            Reference.Use(context =>
            {
                using var frame = CefReference.Take(((cef_v8_context_t*)context)->get_frame_fn(context));
                return frame.Use(pointer =>
                {
                    try
                    {
                        SendResult(pointer, Address, id, success, success ? null : error ?? DescribeRejection(context, value), value, WriteScriptValue);
                    }
                    catch (Exception failure)
                    {
                        SendResult(pointer, Address, id, false, failure.Message);
                    }
                    return 0;
                });
            });
        }

        private static string DescribeRejection(nint context, nint value)
        {
            if (value == 0) { return "undefined"; }
            if (((cef_v8_value_t*)value)->is_string_fn(value) != 0) { return V8Function.ReadString(value); }
            using var global = CefReference.Take(((cef_v8_context_t*)context)->get_global_fn(context));
            using var convert = global.Use(pointer => V8Function.Get(pointer, "String"));
            using var reason = convert.Use(pointer => V8Function.Call(pointer, 0, stackalloc nint[] { value }));
            return reason.Use(V8Function.ReadString);
        }

        internal static void SendResult(nint frame, ScriptContext address, long id, bool success, string? error, nint result = 0,
            Action<nint, MessageList, int>? write = null) =>
            ScriptMessage.Send(frame, cef_process_id_t.PID_BROWSER, ScriptMessageKind.Result, address, 3, list =>
            {
                ScriptMessage.WriteRequestId(list, id);
                list.SetBool(ScriptMessage.HeaderSize + 1, success);
                if (success)
                {
                    write!(result, list, ScriptMessage.HeaderSize + 2);
                }
                else
                {
                    list.SetString(ScriptMessage.HeaderSize + 2, error!);
                }
            });

        public void Dispose()
        {
            evaluations.Clear();
            DisposeBindings();
            Reference.Dispose();
        }
    }
}
