using System.Reflection;
using System.Text.Json;

internal static class StructProbe
{
    public static void Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var rows = new List<object>();
        foreach (var name in new[] { "DraggableRegion", "KeyEvent", "MouseEvent", "Structs.AudioParameters",
            "Structs.CompositionUnderline", "Structs.CursorInfo", "Structs.DomRect", "Structs.Point",
            "Structs.Range", "Structs.Rect", "Structs.ScreenInfo", "Structs.Size", "Structs.TouchEvent" })
        {
            var type = assembly.GetType("CefSharp." + name, true)!;
            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            foreach (var ctor in type.GetConstructors().Cast<ConstructorInfo?>().DefaultIfEmpty())
            {
                var parameters = ctor?.GetParameters() ?? [];
                var args = parameters.Select((p, i) => Value(p.ParameterType, i)).ToArray();
                var model = ctor == null ? Activator.CreateInstance(type)! : ctor.Invoke(args);
                var values = new List<object>();
                foreach (var p in properties)
                {
                    int index = Array.FindIndex(parameters, arg => string.Equals(arg.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                    var initial = p.GetValue(model);
                    if (index >= 0 && !Equals(initial, args[index])) throw new InvalidDataException(p.Name);
                    if (index < 0 && !Equals(initial, Activator.CreateInstance(p.PropertyType)))
                        throw new InvalidDataException(type.Name + "." + p.Name + " default");

                    object? changed = null;
                    if (p.SetMethod?.IsPublic == true)
                    {
                        changed = p.PropertyType.IsEnum
                            ? Enum.GetValues(p.PropertyType).Cast<object>().First(v => !Equals(v, initial))
                            : initial is bool flag ? !flag : Value(p.PropertyType, values.Count + 7);
                        var copy = System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(model);
                        p.SetValue(model, changed);
                        if (Equals(initial, changed) || !Equals(changed, p.GetValue(model)) || !Equals(initial, p.GetValue(copy)))
                            throw new InvalidDataException(type.Name + "." + p.Name + " change");
                        p.SetValue(model, initial);
                        if (!Equals(initial, p.GetValue(model))) throw new InvalidDataException(p.Name + " restore");
                    }
                    values.Add(new { p.Name, getter = Id(p.GetMethod!), setter = changed == null ? null : Id(p.SetMethod!),
                        initial = initial is IntPtr pointer ? pointer.ToInt64() : initial, changed = changed is IntPtr other ? other.ToInt64() : changed });
                }
                if (parameters.Any(arg => !properties.Any(p => string.Equals(arg.Name, p.Name, StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidDataException(type.Name + " constructor arguments");
                rows.Add(new { type = type.FullName, constructor = ctor == null ? null : Id(ctor), values });
            }
            if (name == "Structs.Rect")
            {
                var scale = type.GetMethod("ScaleByDpi")!;
                var rect = Activator.CreateInstance(type, -5, 3, 11, 13)!;
                foreach (float dpi in new[] { 1f, 1.5f, 2f })
                {
                    var scaled = scale.Invoke(rect, [dpi])!;
                    var expected = Activator.CreateInstance(type, (int)Math.Ceiling(-5 / dpi), (int)Math.Ceiling(3 / dpi),
                        (int)Math.Ceiling(11 / dpi), (int)Math.Ceiling(13 / dpi));
                    if (!scaled.Equals(expected)) throw new InvalidDataException("ScaleByDpi");
                    rows.Add(new { type = type.FullName, method = Id(scale), dpi, scaled });
                }
            }
        }
        if (rows.Count != 17) throw new InvalidDataException("Missing struct observations");
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
        Console.WriteLine($"{rows.Count} struct observations");
    }

    private static string Id(MethodBase method) => $"CefSharp/0x{method.MetadataToken:x8}";

    private static object Value(Type type, int index)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(int)) return 17 + index;
        if (type == typeof(float)) return 0.125f + index;
        if (type == typeof(double)) return 0.25 + index;
        if (type == typeof(uint)) return 0xff304050u + (uint)index;
        if (type == typeof(bool)) return true;
        if (type == typeof(IntPtr)) return new IntPtr(127 + index);
        if (type.Name == "CefEventFlags") return Enum.ToObject(type, 6);
        if (type.IsEnum) return Enum.GetValues(type).Cast<object>().First(v => Convert.ToInt32(v) != 0);
        if (type.Name == "Rect") return Activator.CreateInstance(type, -3, 5, 17, 31)!;
        if (type.Name is "Point" or "Size" or "Range") return Activator.CreateInstance(type, 2 + index, 9 + index)!;
        throw new InvalidDataException(type.FullName);
    }
}
