using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;

namespace Backend.Ipc
{
    internal static class ScriptValue
    {
        internal const int MaxDepth = 64;

        internal enum Composite { Array, Object, Date, ArrayBuffer }

        internal static object? Read(MessageList values, int index, int depth = 0)
        {
            if (depth > MaxDepth)
            {
                throw new InvalidOperationException("CEF script result exceeds the nesting limit.");
            }
            return values.Type(index) switch
            {
                cef_value_type_t.VTYPE_NULL => null,
                cef_value_type_t.VTYPE_BOOL => values.Bool(index),
                cef_value_type_t.VTYPE_INT => values.Int(index),
                cef_value_type_t.VTYPE_DOUBLE => values.Double(index),
                cef_value_type_t.VTYPE_STRING => values.String(index),
                cef_value_type_t.VTYPE_LIST => values.ReadList(index, list => ReadComposite(list, depth)),
                _ => throw new InvalidOperationException("Invalid CEF script result.")
            };
        }

        private static object ReadComposite(MessageList values, int depth)
        {
            switch ((Composite)values.Int(0))
            {
                case Composite.Array:
                    var array = new List<object?>(values.Count - 1);
                    for (int i = 1, count = values.Count; i < count; ++i)
                    {
                        array.Add(Read(values, i, depth + 1));
                    }
                    return array;
                case Composite.Object when values.Count % 2 == 1:
                    IDictionary<string, object?> result = new ExpandoObject();
                    for (int i = 1, count = values.Count; i < count; i += 2)
                    {
                        result.Add(values.String(i), Read(values, i + 1, depth + 1));
                    }
                    return result;
                case Composite.Date when values.Count == 2:
                    return ReadDate(long.Parse(values.String(1), CultureInfo.InvariantCulture));
                case Composite.ArrayBuffer when values.Count == 2:
                    return Convert.FromBase64String(values.String(1));
                default:
                    throw new InvalidOperationException("Invalid CEF script result collection.");
            }
        }

        private static DateTime ReadDate(long microseconds)
        {
            var epoch = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            if (microseconds > (DateTime.MaxValue.Ticks - epoch.Ticks) / 10)
            {
                return DateTime.MaxValue;
            }
            if (microseconds < -epoch.Ticks / 10)
            {
                return DateTime.MinValue.ToLocalTime();
            }
            return epoch.AddTicks(microseconds * 10).ToLocalTime();
        }
    }
}
