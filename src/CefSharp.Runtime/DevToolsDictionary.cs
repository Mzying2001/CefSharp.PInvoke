using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections;
using System.Collections.Generic;

namespace CefSharp.Core
{
    internal static unsafe class DevToolsDictionary
    {
        internal static CefReference Create(IDictionary<string, object> values) => CreateDictionary(values, Parents());

        private static CefReference CreateDictionary(IEnumerable<KeyValuePair<string, object>> values, HashSet<object> parents)
        {
            var dictionary = CefReference.Take(NativeMethods.cef_dictionary_value_create());
            try
            {
                dictionary.Use(pointer =>
                {
                    var native = (cef_dictionary_value_t*)pointer;
                    foreach (var item in values)
                    {
                        using var value = CreateValue(item.Value, parents);
                        if (MessageHeaders.WithString(item.Key, key => value.Use(child =>
                            native->set_value_fn(pointer, key, Transfer(child)))) == 0)
                        {
                            throw new InvalidOperationException($"CEF rejected DevTools argument '{item.Key}'.");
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

        private static CefReference CreateList(IEnumerable items, HashSet<object> parents)
        {
            var list = CefReference.Take(NativeMethods.cef_list_value_create());
            try
            {
                list.Use(pointer =>
                {
                    var native = (cef_list_value_t*)pointer;
                    nuint index = 0;
                    foreach (var item in items)
                    {
                        using var value = CreateValue(item, parents);
                        if (value.Use(child => native->set_value_fn(pointer, index, Transfer(child))) == 0)
                        {
                            throw new InvalidOperationException($"CEF rejected DevTools list item {index}.");
                        }
                        index++;
                    }
                    return 0;
                });
                return list;
            }
            catch
            {
                list.Dispose();
                throw;
            }
        }

        internal static T WithValue<T>(object? value, Func<nint, T> consume)
        {
            using var item = CreateValue(value, Parents());
            return item.Use(p => consume(Transfer(p)));
        }

        private static CefReference CreateValue(object? value, HashSet<object> parents)
        {
            var item = CefReference.Take(NativeMethods.cef_value_create());
            try
            {
                if (item.Use(pointer => Set(pointer, value, parents)) == 0)
                {
                    throw new InvalidOperationException("CEF rejected a DevTools argument value.");
                }
                return item;
            }
            catch
            {
                item.Dispose();
                throw;
            }
        }

        private static int Set(nint self, object? value, HashSet<object> parents)
        {
            var native = (cef_value_t*)self;
            switch (value)
            {
                case null: return native->set_null_fn(self);
                case bool flag: return native->set_bool_fn(self, flag ? 1 : 0);
                case byte octet: return native->set_int_fn(self, octet);
                case int integer: return native->set_int_fn(self, integer);
                case double number: return native->set_double_fn(self, number);
                case float number: return native->set_double_fn(self, number);
                case decimal number: return native->set_double_fn(self, (double)number);
                case string text: return MessageHeaders.WithString(text, pointer => native->set_string_fn(self, pointer));
                case IDictionary dictionary:
                    using (var child = Visit(dictionary, parents, () => CreateDictionary(Entries(dictionary), parents)))
                    {
                        return child.Use(pointer => native->set_dictionary_fn(self, Transfer(pointer)));
                    }
                case IDictionary<string, object> dictionary:
                    using (var child = Visit(dictionary, parents, () => CreateDictionary(dictionary, parents)))
                    {
                        return child.Use(pointer => native->set_dictionary_fn(self, Transfer(pointer)));
                    }
                case IEnumerable sequence:
                    using (var child = Visit(sequence, parents, () => CreateList(sequence, parents)))
                    {
                        return child.Use(pointer => native->set_list_fn(self, Transfer(pointer)));
                    }
                default: throw new NotSupportedException($"DevTools argument type '{value.GetType()}' is unavailable.");
            }
        }

        private static IEnumerable<KeyValuePair<string, object>> Entries(IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                yield return new KeyValuePair<string, object>(Convert.ToString(entry.Key)!, entry.Value!);
            }
        }

        private static nint Transfer(nint pointer)
        {
            CefReference.AddRef(pointer);
            return pointer;
        }

        private static CefReference Visit(object value, HashSet<object> parents, Func<CefReference> write)
        {
            if (!parents.Add(value)) { throw new ArgumentException("A DevTools argument contains a circular reference."); }
            try { return write(); }
            finally { parents.Remove(value); }
        }

        private static HashSet<object> Parents() => new(new IdentityComparer());

        private sealed class IdentityComparer : IEqualityComparer<object>
        {
            public new bool Equals(object? left, object? right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }
}
