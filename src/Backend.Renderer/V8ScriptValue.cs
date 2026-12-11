using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Backend.Renderer
{
    internal static unsafe class V8ScriptValue
    {
        internal static void Write(nint value, MessageList list, int index) =>
            Write(value, list, index, new List<nint>());

        private static void Write(nint value, MessageList list, int index, List<nint> ancestors)
        {
            var v8 = (cef_v8_value_t*)value;
            if (value == 0 || v8->is_null_fn(value) != 0 || v8->is_undefined_fn(value) != 0)
            {
                list.SetNull(index);
            }
            else if (v8->is_bool_fn(value) != 0)
            {
                list.SetBool(index, v8->get_bool_value_fn(value) != 0);
            }
            else if (v8->is_int_fn(value) != 0 || v8->is_uint_fn(value) != 0)
            {
                double number = v8->get_double_value_fn(value);
                if (number >= int.MinValue && number <= int.MaxValue)
                {
                    list.SetInt(index, v8->get_int_value_fn(value));
                }
                else
                {
                    list.SetDouble(index, number);
                }
            }
            else if (v8->is_double_fn(value) != 0)
            {
                list.SetDouble(index, v8->get_double_value_fn(value));
            }
            else if (v8->is_string_fn(value) != 0)
            {
                list.SetString(index, CefStrings.TakeUserFree(v8->get_string_value_fn(value)) ?? string.Empty);
            }
            else if (v8->is_date_fn(value) != 0)
            {
                WriteComposite(list, index, ScriptValue.Composite.Date,
                    v8->get_date_value_fn(value).val.ToString(CultureInfo.InvariantCulture));
            }
            else if (v8->is_array_buffer_fn(value) != 0)
            {
                var bytes = new byte[checked((int)v8->get_array_buffer_byte_length_fn(value))];
                if (bytes.Length != 0)
                {
                    Marshal.Copy(v8->get_array_buffer_data_fn(value), bytes, 0, bytes.Length);
                }
                WriteComposite(list, index, ScriptValue.Composite.ArrayBuffer, Convert.ToBase64String(bytes));
            }
            else if (v8->is_promise_fn(value) != 0 || v8->is_function_fn(value) != 0)
            {
                throw new NotSupportedException("Promise and function results require JavaScript binding support.");
            }
            else if (v8->is_object_fn(value) != 0)
            {
                WriteObject(value, list, index, ancestors);
            }
            else
            {
                list.SetNull(index);
            }
        }

        private static void WriteComposite(MessageList list, int index, ScriptValue.Composite kind, string text) =>
            list.SetList(index, 2, value =>
            {
                value.SetInt(0, (int)kind);
                value.SetString(1, text);
            });

        private static void WriteObject(nint value, MessageList list, int index, List<nint> ancestors)
        {
            var v8 = (cef_v8_value_t*)value;
            foreach (nint ancestor in ancestors)
            {
                CefReference.AddRef(ancestor);
                if (v8->is_same_fn(value, ancestor) != 0)
                {
                    throw new InvalidOperationException("Cycle found");
                }
            }
            if (ancestors.Count >= ScriptValue.MaxDepth)
            {
                throw new InvalidOperationException("CEF script result exceeds the nesting limit.");
            }

            ancestors.Add(value);
            try
            {
                if (v8->is_array_fn(value) != 0)
                {
                    int length = v8->get_array_length_fn(value);
                    list.SetList(index, checked(1 + length), array =>
                    {
                        array.SetInt(0, (int)ScriptValue.Composite.Array);
                        for (int i = 0; i < length; ++i)
                        {
                            WriteChild(v8->get_value_byindex_fn(value, i), array, i + 1, ancestors);
                        }
                    });
                    return;
                }

                var keys = GetKeys(value);
                if (keys == null)
                {
                    list.SetNull(index);
                    return;
                }
                list.SetList(index, checked(1 + 2 * keys.Count), dictionary =>
                {
                    dictionary.SetInt(0, (int)ScriptValue.Composite.Object);
                    for (int i = 0; i < keys.Count; ++i)
                    {
                        string key = keys[i];
                        dictionary.SetString(1 + 2 * i, key);
                        fixed (char* buffer = key)
                        {
                            var native = CefStrings.Borrow(buffer, key.Length);
                            WriteChild(v8->get_value_bykey_fn(value, (nint)(&native)), dictionary, 2 + 2 * i, ancestors);
                        }
                    }
                });
            }
            finally
            {
                ancestors.RemoveAt(ancestors.Count - 1);
            }
        }

        private static List<string>? GetKeys(nint value)
        {
            var v8 = (cef_v8_value_t*)value;
            nint keys = NativeMethods.cef_string_list_alloc();
            if (keys == 0)
            {
                throw new InvalidOperationException("CEF could not allocate V8 object keys.");
            }
            try
            {
                var result = new List<string>();
                if (v8->get_keys_fn(value, keys) == 0 || NativeMethods.cef_string_list_size(keys) == 0)
                {
                    return null;
                }
                for (nuint i = 0, count = NativeMethods.cef_string_list_size(keys); i < count; i++)
                {
                    cef_string_utf16_t native = default;
                    int read = NativeMethods.cef_string_list_value(keys, i, (nint)(&native));
                    string key = CefStrings.TakeOutput(&native);
                    if (read == 0)
                    {
                        throw new InvalidOperationException("CEF could not read a V8 object key.");
                    }
                    fixed (char* buffer = key)
                    {
                        var text = CefStrings.Borrow(buffer, key.Length);
                        if (!key.StartsWith("__", StringComparison.Ordinal) &&
                            v8->has_value_bykey_fn(value, (nint)(&text)) != 0)
                        {
                            result.Add(key);
                        }
                    }
                }
                return result;
            }
            finally
            {
                NativeMethods.cef_string_list_free(keys);
            }
        }

        private static void WriteChild(nint value, MessageList list, int index, List<nint> ancestors)
        {
            try
            {
                Write(value, list, index, ancestors);
            }
            finally
            {
                if (value != 0)
                {
                    CefReference.Release(value);
                }
            }
        }
    }
}
