using System.Collections;
using System.Reflection;
using System.Text.Json;

internal static class ValueProbe
{
    public static void Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var rows = new List<object>();
        foreach (bool positive in new[] { false, true })
        {
            object? ssl = null;
            foreach (var name in new[] { "SslStatus", "NavigationEntry", "AcceleratedPaintInfo", "DomNode",
                "LoadUrlAsyncResponse", "ResourceRequestHandlerFactoryItem", "WaitForSelectorAsyncResponse",
                "RenderProcess.V8Exception", "Preferences.SetPreferenceResponse", "Preferences.SetProxyResponse",
                "Internals.MethodInvocation", "Internals.TryCallMethodResult" })
            {
                var type = assembly.GetType("CefSharp." + name, true)!;
                foreach (var ctor in type.GetConstructors())
                {
                    var parameters = ctor.GetParameters();
                    object? Input(ParameterInfo p)
                    {
                        var t = p.ParameterType;
                        if (p.Name == "sslStatus") return ssl;
                        if (p.Name == "certificate") return null;
                        if (p.Name == "attributes") return new Dictionary<string, string> { ["id"] = "test", ["title"] = "文本" };
                        if (p.Name == "httpStatusCode") return positive ? 200 : 404;
                        if (p.Name == "errorCode") return Enum.ToObject(t, 0);
                        if (t.IsEnum) return Enum.GetValues(t).GetValue(positive ? 1 : 0);
                        if (t == typeof(DateTime)) return new DateTime(2024, 2, 29, 12, 34, 56, DateTimeKind.Utc);
                        if (t == typeof(bool)) return positive;
                        if (t == typeof(string) || t == typeof(object)) return "值-" + p.Name;
                        if (t == typeof(byte[])) return new byte[] { 0, 127, 255 };
                        if (t == typeof(IntPtr)) return new IntPtr(73);
                        if (t == typeof(int)) return 17 + p.Position;
                        if (t == typeof(long)) return 1L << 40;
                        if (t == typeof(long?)) return positive ? 42L : null;
                        throw new InvalidDataException(p.ToString());
                    }
                    var args = parameters.Select(Input).ToArray();
                    var instance = ctor.Invoke(args);
                    if (name == "SslStatus") ssl = instance;
                    var methods = new List<MethodBase> { ctor };
                    foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (p.GetIndexParameters().Length != 0) continue;
                        var actual = p.GetValue(instance);
                        int index = Array.FindIndex(parameters, x => string.Equals(x.Name,
                            p.Name == "X509Certificate" ? "certificate" : p.Name, StringComparison.OrdinalIgnoreCase));
                        object? expected = index >= 0 ? args[index] : p.Name switch
                        {
                            "Success" => name == "WaitForSelectorAsyncResponse" || positive,
                            "ElementAdded" => false,
                            "ErrorMessage" => string.Empty,
                            "ElementId" or "TagName" => null,
                            "AttributeNames" when ((IEnumerable<string>)actual!).SequenceEqual(new[] { "id", "title" }) => actual,
                            "Parameters" when actual is IList { Count: 0 } => actual,
                            _ => throw new InvalidDataException(p.ToString())
                        };
                        if (!Equals(actual, expected)) throw new InvalidDataException($"{name}.{p.Name}: {actual} vs {expected}");
                        methods.Add(p.GetMethod!);
                    }
                    if (name == "DomNode")
                    {
                        var has = type.GetMethod("HasAttribute")!;
                        var item = type.GetProperty("Item")!.GetMethod!;
                        var enumerate = type.GetMethod("GetEnumerator")!;
                        if (!Equals(has.Invoke(instance, ["title"]), true) || !Equals(has.Invoke(instance, ["missing"]), false) ||
                            !Equals(item.Invoke(instance, ["title"]), "文本")) throw new InvalidDataException(name);
                        using var iterator = (IEnumerator<KeyValuePair<string, string>>)enumerate.Invoke(instance, null)!;
                        var seen = new Dictionary<string, string>();
                        while (iterator.MoveNext()) seen.Add(iterator.Current.Key, iterator.Current.Value);
                        if (seen.Count != 2 || seen["id"] != "test" || seen["title"] != "文本") throw new InvalidDataException(name);
                        methods.AddRange([has, item, enumerate]);
                    }
                    foreach (var method in methods)
                        rows.Add(new { type = method.DeclaringType!.FullName, method.Name, id = $"CefSharp/0x{method.MetadataToken:x8}", positive });
                    (instance as IDisposable)?.Dispose();
                }
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }
}
