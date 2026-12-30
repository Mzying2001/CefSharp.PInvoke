using System.Collections;
using System.Reflection;
using System.Text.Json;

public class ProtocolProbe : DispatchProxy
{
    private readonly List<object> records = new();
    private string? operation;
    private string? command;
    private object? payload;
    private object? answer;
    private bool fail;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (operation != null || method == null || args == null)
            throw new InvalidOperationException("Expected one protocol operation.");
        operation = method.Name;
        command = (string)args[0]!;
        payload = args[1];
        if (method.ReturnType == typeof(bool)) return true;
        if (method.ReturnType == typeof(void)) return null;
        var response = method.ReturnType.GetGenericArguments().Single();
        var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(response))!;
        answer = source.GetType().GetProperty("Task")!.GetValue(source);
        if (fail)
        {
            source.GetType().GetMethod("SetException", new[] { typeof(Exception) })!
                .Invoke(source, new object[] { new InvalidOperationException(command) });
        }
        else
        {
            source.GetType().GetMethod("SetResult")!.Invoke(source, new object?[] { null });
        }
        return answer;
    }

    private static object? Value(Type type, int position)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return "sample-" + position;
        if (type == typeof(bool)) return true;
        if (type == typeof(int)) return 10 + position;
        if (type == typeof(double)) return 10.5 + position;
        if (type == typeof(long)) return 100L + position;
        if (type == typeof(object)) return "value";
        if (type.IsArray) return Array.CreateInstance(type.GetElementType()!, 0);
        if (type.IsEnum) return Enum.GetValues(type).GetValue(0);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IList<>))
            return Activator.CreateInstance(typeof(List<>).MakeGenericType(type.GenericTypeArguments));
        if (type.GetConstructor(Type.EmptyTypes) != null) return Activator.CreateInstance(type);
        throw new InvalidOperationException(type.FullName);
    }

    public static void Run(Assembly assembly, string output)
    {
        var client = assembly.GetType("CefSharp.DevTools.IDevToolsClient", true)!;
        var probe = (ProtocolProbe)Create(client, typeof(ProtocolProbe));
        foreach (var type in assembly.GetExportedTypes().Where(t => t.Namespace?.StartsWith("CefSharp.DevTools.") == true &&
            t.GetConstructor(new[] { client }) != null))
        {
            var target = Activator.CreateInstance(type, probe)!;
            var domain = type.Namespace!.Split('.').Last();
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public))
            {
                if (!method.Name.EndsWith("Async")) continue;
                var parameters = method.GetParameters();
                foreach (var omit in new[] { false, true })
                {
                    probe.fail = omit;
                    var args = parameters.Select(p => omit && p.IsOptional ? p.DefaultValue : Value(p.ParameterType, p.Position)).ToArray();
                    probe.operation = null;
                    var result = method.Invoke(target, args);
                    var expected = domain + "." + method.Name[..^5];
                    var keys = ((IDictionary?)probe.payload)?.Keys.Cast<string>().Order(StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
                    if (probe.operation != "ExecuteDevToolsMethodAsync" || !ReferenceEquals(result, probe.answer) ||
                        !string.Equals(probe.command, expected, StringComparison.OrdinalIgnoreCase) ||
                        parameters.Any(p => args[p.Position] != null && !keys.Contains(p.Name)) ||
                        keys.Any(key => !parameters.Any(p => p.Name == key)))
                        throw new InvalidOperationException($"{expected} => {probe.command} ({string.Join(",", keys)})");
                    foreach (var parameter in parameters)
                    {
                        var value = args[parameter.Position];
                        if (value is string or bool or int or long or double &&
                            !Equals(((IDictionary)probe.payload!)[parameter.Name!], value))
                            throw new InvalidOperationException(expected + "." + parameter.Name);
                    }
                    var task = (Task)result!;
                    if (omit ? task.Exception?.InnerException?.Message != probe.command : !task.IsCompletedSuccessfully)
                        throw new InvalidOperationException("Protocol result mismatch: " + expected);
                    probe.records.Add(new { type = type.FullName, method = method.ToString(), token = $"0x{method.MetadataToken:x8}", probe.command, omit, keys });
                }
            }
            foreach (var evt in type.GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var handler = Delegate.CreateDelegate(evt.EventHandlerType!, typeof(ProtocolProbe).GetMethod(nameof(Receive))!);
                foreach (bool add in new[] { true, false })
                {
                    probe.operation = null;
                    if (add) evt.AddEventHandler(target, handler);
                    else evt.RemoveEventHandler(target, handler);
                    if (probe.operation != (add ? "AddEventHandler" : "RemoveEventHandler") ||
                        !ReferenceEquals(probe.payload, handler) ||
                        !string.Equals(probe.command, domain + "." + evt.Name, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(evt.Name);
                }
                probe.records.Add(new { type = type.FullName, eventName = evt.Name, probe.command,
                    add = $"0x{evt.AddMethod!.MetadataToken:x8}", remove = $"0x{evt.RemoveMethod!.MetadataToken:x8}" });
            }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(probe.records));
        Console.WriteLine($"Protocol records: {probe.records.Count}");
    }

    public static void Receive(object sender, EventArgs args) { }
}
