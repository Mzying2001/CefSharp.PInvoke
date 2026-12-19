using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using Kind = CefSharp.Enums.ValueType;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeValue(CefReference reference) : IValue
    {
        ~RuntimeValue() => reference.Dispose();

        public void Dispose()
        {
            reference.Dispose();
            GC.SuppressFinalize(this);
        }

        public Kind Type => reference.Use(p => (Kind)((cef_value_t*)p)->get_type_fn(p));
        public bool GetBool() => reference.Use(p => ((cef_value_t*)p)->get_bool_fn(p) != 0);
        public int GetInt() => reference.Use(p => ((cef_value_t*)p)->get_int_fn(p));
        public double GetDouble() => reference.Use(p => ((cef_value_t*)p)->get_double_fn(p));
        public string GetString() => reference.Use(p => CefStrings.TakeUserFree(((cef_value_t*)p)->get_string_fn(p)) ?? "");

        public IDictionary<string, IValue>? GetDictionary() => Dictionary<IValue>(p => new RuntimeValue(CefReference.Take(p)));
        public IList<IValue> GetList() => List<IValue>(p => new RuntimeValue(CefReference.Take(p)));

        public object? GetObject() => Type switch
        {
            Kind.Bool => GetBool(),
            Kind.Int => GetInt(),
            Kind.Double => GetDouble(),
            Kind.String => GetString(),
            Kind.Dictionary => Dictionary(ConvertChild),
            Kind.List => List(ConvertChild),
            _ => null
        };

        internal static object? ConvertChild(nint pointer)
        {
            if (pointer == 0) { return null; }
            using var child = new RuntimeValue(CefReference.Take(pointer));
            return child.GetObject();
        }

        private Dictionary<string, T>? Dictionary<T>(Func<nint, T> convert) => reference.Use(p =>
            ReadDictionary(((cef_value_t*)p)->get_dictionary_fn(p), convert));

        internal static Dictionary<string, T>? ReadDictionary<T>(nint dictionary, Func<nint, T> convert)
        {
            if (dictionary == 0) { return null; }
            using var owner = CefReference.Take(dictionary);
            var native = (cef_dictionary_value_t*)dictionary;
            if (native->get_size_fn(dictionary) == 0) { return null; }
            using var keys = new CefStringContainer(CefStringContainerKind.List);
            keys.ReadKeys(dictionary);
            var result = new Dictionary<string, T>();
            for (int i = 0; i < keys.Count; i++)
            {
                var key = keys.GetValue(i);
                fixed (char* buffer = key)
                {
                    var input = CefStrings.Borrow(buffer, key.Length);
                    result.Add(key, convert(native->get_value_fn(dictionary, (nint)(&input))));
                }
            }
            return result;
        }

        private List<T> List<T>(Func<nint, T> convert) => reference.Use(p =>
        {
            var list = ((cef_value_t*)p)->get_list_fn(p);
            if (list == 0) { throw new InvalidOperationException("Expected a CEF list."); }
            using var owner = CefReference.Take(list);
            var native = (cef_list_value_t*)list;
            var count = native->get_size_fn(list);
            var result = new List<T>(checked((int)count));
            for (nuint i = 0; i < count; i++) { result.Add(convert(native->get_value_fn(list, i))); }
            return result;
        });
    }
}
