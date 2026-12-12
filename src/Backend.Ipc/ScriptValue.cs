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

        internal enum Composite { Array, Object, Date, ArrayBuffer, Callback }

        internal static object? Read(MessageList values, int index, Func<long, object>? callback = null, int depth = 0)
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
                cef_value_type_t.VTYPE_LIST => values.ReadList(index, list => ReadComposite(list, callback, depth)),
                _ => throw new InvalidOperationException("Invalid CEF script result.")
            };
        }

        private static object ReadComposite(MessageList values, Func<long, object>? callback, int depth)
        {
            switch ((Composite)values.Int(0))
            {
                case Composite.Array:
                    var array = new List<object?>(values.Count - 1);
                    for (int i = 1, count = values.Count; i < count; ++i)
                    {
                        array.Add(Read(values, i, callback, depth + 1));
                    }
                    return array;
                case Composite.Object when values.Count % 2 == 1:
                    IDictionary<string, object?> result = new ExpandoObject();
                    for (int i = 1, count = values.Count; i < count; i += 2)
                    {
                        result.Add(values.String(i), Read(values, i + 1, callback, depth + 1));
                    }
                    return result;
                case Composite.Date when values.Count == 2:
                    return ReadDate(long.Parse(values.String(1), CultureInfo.InvariantCulture));
                case Composite.ArrayBuffer when values.Count == 2:
                    return Convert.FromBase64String(values.String(1));
                case Composite.Callback when values.Count == 2 && callback != null:
                    return callback(ScriptMessage.ReadId(values, 1));
                default:
                    throw new InvalidOperationException("Invalid CEF script result collection.");
            }
        }

        internal static void Write(MessageList values, int index, object? value, int depth = 0)
        {
            if (depth > MaxDepth) { throw new InvalidOperationException("CEF script value exceeds the nesting limit."); }
            switch (value)
            {
                case null: values.SetNull(index); break;
                case bool boolean: values.SetBool(index, boolean); break;
                case int integer: values.SetInt(index, integer); break;
                case double number: values.SetDouble(index, number); break;
                case string text: values.SetString(index, text); break;
                case DateTime date:
                    values.SetList(index, 2, dateValue =>
                    {
                        dateValue.SetInt(0, (int)Composite.Date);
                        dateValue.SetString(1, ToCefTime(date).ToString(CultureInfo.InvariantCulture));
                    });
                    break;
                case byte[] bytes:
                    values.SetList(index, 2, buffer =>
                    {
                        buffer.SetInt(0, (int)Composite.ArrayBuffer);
                        buffer.SetString(1, Convert.ToBase64String(bytes));
                    });
                    break;
                case IList<object?> array:
                    values.SetList(index, checked(1 + array.Count), items =>
                    {
                        items.SetInt(0, (int)Composite.Array);
                        for (int i = 0; i < array.Count; i++) { Write(items, i + 1, array[i], depth + 1); }
                    });
                    break;
                case IDictionary<string, object?> dictionary:
                    values.SetList(index, checked(1 + 2 * dictionary.Count), items =>
                    {
                        items.SetInt(0, (int)Composite.Object);
                        int next = 1;
                        foreach (var entry in dictionary)
                        {
                            items.SetString(next++, entry.Key);
                            Write(items, next++, entry.Value, depth + 1);
                        }
                    });
                    break;
                default: throw new NotSupportedException($"CEF script value '{value.GetType().Name}' is unsupported.");
            }
        }

        internal static long ToCefTime(DateTime value) =>
            (value.ToUniversalTime().Ticks - new DateTime(1601, 1, 1).Ticks) / 10;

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
