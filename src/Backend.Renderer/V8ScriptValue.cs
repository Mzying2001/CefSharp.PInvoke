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
        internal static void Write(nint value, MessageList list, int index, Func<nint, long>? register = null) =>
            Write(value, list, index, new List<nint>(), register);

        private static void Write(nint value, MessageList list, int index, List<nint> ancestors, Func<nint, long>? register)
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
            else if (v8->is_function_fn(value) != 0 && register != null)
            {
                WriteComposite(list, index, ScriptValue.Composite.Callback, register(value).ToString(CultureInfo.InvariantCulture));
            }
            else if (v8->is_promise_fn(value) != 0 || v8->is_function_fn(value) != 0)
            {
                throw new NotSupportedException("Promise and function results require JavaScript binding support.");
            }
            else if (v8->is_object_fn(value) != 0)
            {
                WriteObject(value, list, index, ancestors, register);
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

        private static void WriteObject(nint value, MessageList list, int index, List<nint> ancestors, Func<nint, long>? register)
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
                            WriteChild(v8->get_value_byindex_fn(value, i), array, i + 1, ancestors, register);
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
                            WriteChild(v8->get_value_bykey_fn(value, (nint)(&native)), dictionary, 2 + 2 * i, ancestors, register);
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

        private static void WriteChild(nint value, MessageList list, int index, List<nint> ancestors, Func<nint, long>? register)
        {
            try
            {
                Write(value, list, index, ancestors, register);
            }
            finally
            {
                if (value != 0)
                {
                    CefReference.Release(value);
                }
            }
        }

        internal static CefReference Create(object? value) => value switch
        {
            null => CefReference.Take(NativeMethods.cef_v8_value_create_null()),
            bool boolean => CefReference.Take(NativeMethods.cef_v8_value_create_bool(boolean ? 1 : 0)),
            int integer => CefReference.Take(NativeMethods.cef_v8_value_create_int(integer)),
            double number => CefReference.Take(NativeMethods.cef_v8_value_create_double(number)),
            string text => CreateString(text),
            DateTime date => CefReference.Take(NativeMethods.cef_v8_value_create_date(new cef_basetime_t { val = ScriptValue.ToCefTime(date) })),
            byte[] bytes => CreateBuffer(bytes),
            IList<object?> array => CreateArray(array),
            IDictionary<string, object?> dictionary => CreateObject(dictionary),
            _ => throw new NotSupportedException($"Cannot create a V8 value for '{value.GetType().Name}'.")
        };

        internal static CefReference CreateString(string value)
        {
            fixed (char* text = value)
            {
                var native = CefStrings.Borrow(text, value.Length);
                return CefReference.Take(NativeMethods.cef_v8_value_create_string((nint)(&native)));
            }
        }

        private static CefReference CreateBuffer(byte[] bytes)
        {
            byte empty = 0;
            fixed (byte* data = bytes)
            {
                return CefReference.Take(NativeMethods.cef_v8_value_create_array_buffer_with_copy(
                    (nint)(bytes.Length == 0 ? &empty : data), (nuint)bytes.Length));
            }
        }

        private static CefReference CreateArray(IList<object?> values)
        {
            var array = CefReference.Take(NativeMethods.cef_v8_value_create_array(values.Count));
            try
            {
                array.Use(pointer =>
                {
                    for (int i = 0; i < values.Count; i++)
                    {
                        using var item = Create(values[i]);
                        item.Use(value =>
                        {
                            CefReference.AddRef(value);
                            if (((cef_v8_value_t*)pointer)->set_value_byindex_fn(pointer, i, value) == 0)
                            {
                                throw new InvalidOperationException("CEF could not set a JavaScript array element.");
                            }
                            return 0;
                        });
                    }
                    return 0;
                });
                return array;
            }
            catch { array.Dispose(); throw; }
        }

        private static CefReference CreateObject(IDictionary<string, object?> values)
        {
            var result = CefReference.Take(NativeMethods.cef_v8_value_create_object(0, 0));
            try
            {
                result.Use(pointer =>
                {
                    foreach (var property in values)
                    {
                        using var child = Create(property.Value);
                        V8Function.Set(pointer, property.Key, child);
                    }
                    return 0;
                });
                return result;
            }
            catch { result.Dispose(); throw; }
        }
    }
}
