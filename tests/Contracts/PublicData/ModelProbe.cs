using System.Reflection;
using System.Text.Json;

internal static class ModelProbe
{
    public static void Run(Assembly assembly, string output)
    {
        var rows = new List<object>();
        foreach (string name in new[] { "Cookie", "CefCustomScheme", "DownloadItem", "JavascriptException",
            "JavascriptStackFrame", "PdfPrintSettings", "UrlParts", "Internals.MethodInvocationResult",
            "Internals.MethodParameter", "JavascriptBinding.JavascriptBindingSettings", "BindingOptions" })
        {
            var type = assembly.GetType("CefSharp." + name, true)!;
            var ctor = type.GetConstructor(Type.EmptyTypes)!;
            var model = ctor.Invoke(null);
            var other = ctor.Invoke(null);
            if (ReferenceEquals(model, other)) throw new InvalidDataException(name);
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public))
            {
                if (property.GetMethod?.IsPublic != true || property.SetMethod?.IsPublic != true) continue;
                if (property.Name == "JavascriptBindingApiGlobalObjectName") property.SetValue(model, "fixture_1");
                var initial = property.GetValue(model);
                var control = property.GetValue(other);
                var value = Alternate(property.PropertyType, initial);
                property.SetValue(model, value);
                if (!Same(value, property.GetValue(model)) || Same(value, initial) ||
                    !Same(control, property.GetValue(other))) throw new InvalidDataException(name + "." + property.Name);
                property.SetValue(model, initial);
                if (!Same(initial, property.GetValue(model))) throw new InvalidDataException(property.Name + " restore");
                rows.Add(new
                {
                    type = type.FullName, property = property.Name,
                    constructor = Id(ctor), getter = Id(property.GetMethod), setter = Id(property.SetMethod),
                    before = Show(initial), changed = Show(value), restored = Show(property.GetValue(model))
                });
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Id(MethodBase method) => $"{method.Module.Assembly.GetName().Name}/0x{method.MetadataToken:x8}";

    private static bool Same(object? left, object? right) => left is Array && right is Array ? Show(left) == Show(right) : Equals(left, right);

    private static string? Show(object? value) => value switch
    {
        null => null,
        Type t => t.FullName,
        ManagedProbe proxy => proxy.GetType().GetInterfaces().Last().FullName,
        _ => JsonSerializer.Serialize(value)
    };

    private static object Alternate(Type type, object? initial)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(bool)) return !(bool)initial!;
        if (type == typeof(string)) return "fixture";
        if (type == typeof(double)) return 1.25;
        if (type == typeof(int)) return 47;
        if (type == typeof(long)) return 4294967300L;
        if (type == typeof(DateTime)) return new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        if (type == typeof(object)) return "payload";
        if (type == typeof(Type)) return typeof(string);
        if (type.IsEnum) return Enum.GetValues(type).Cast<object>().First(x => !x.Equals(initial));
        if (type == typeof(string[])) return new[] { "https://example.invalid" };
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 2);
        if (type.IsInterface) return DispatchProxy.Create(type, typeof(ManagedProbe));
        throw new InvalidDataException(type.FullName);
    }
}
