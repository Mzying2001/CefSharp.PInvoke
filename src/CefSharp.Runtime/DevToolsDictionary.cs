using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;

namespace CefSharp.Core
{
    internal static unsafe class DevToolsDictionary
    {
        internal static CefReference Create(IDictionary<string, object> values)
        {
            var dictionary = CefReference.Take(NativeMethods.cef_dictionary_value_create());
            try
            {
                dictionary.Use(pointer =>
                {
                    foreach (var item in values)
                    {
                        fixed (char* chars = item.Key)
                        {
                            var key = CefStrings.Borrow(chars, item.Key.Length);
                            if (Set(pointer, (nint)(&key), item.Value) == 0)
                            {
                                throw new InvalidOperationException($"CEF rejected DevTools argument '{item.Key}'.");
                            }
                        }
                    }
                    return 0;
                });
                return dictionary;
            }
            catch
            {
                dictionary.Dispose();
                throw;
            }
        }

        private static int Set(nint self, nint name, object? value)
        {
            var dictionary = (cef_dictionary_value_t*)self;
            switch (value)
            {
                case null:
                    return dictionary->set_null_fn(self, name);
                case bool flag:
                    return dictionary->set_bool_fn(self, name, flag ? 1 : 0);
                case int integer:
                    return dictionary->set_int_fn(self, name, integer);
                case double number:
                    return dictionary->set_double_fn(self, name, number);
                case float number:
                    return dictionary->set_double_fn(self, name, number);
                case string text:
                    fixed (char* chars = text)
                    {
                        var native = CefStrings.Borrow(chars, text.Length);
                        return dictionary->set_string_fn(self, name, (nint)(&native));
                    }
                case IDictionary<string, object> nested:
                    using (var child = Create(nested))
                    {
                        return child.Use(pointer =>
                        {
                            CefReference.AddRef(pointer);
                            return dictionary->set_dictionary_fn(self, name, pointer);
                        });
                    }
                default:
                    throw new NotSupportedException($"DevTools argument type '{value.GetType()}' is unavailable.");
            }
        }
    }
}
