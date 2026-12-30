using System.Reflection;
using System.Text.Json;

public class MessageBindingProbe : DispatchProxy
{
    private readonly List<string> requests = new();
    private readonly object message = new Dictionary<string, object> { ["value"] = 42 };

    protected override object Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != "Bind" || args is not [object value, Type target] || !ReferenceEquals(message, value))
            throw new InvalidDataException("Unexpected binding request");
        requests.Add(target.FullName!);
        if (target == typeof(int)) return 42;
        if (target == typeof(string)) return "bound";
        throw new NotSupportedException(target.FullName);
    }

    // SetBinder is global. This mode runs in a dedicated process.
    public static void Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var type = assembly.GetType("CefSharp.JavascriptMessageReceivedEventArgs", true)!;
        var binder = (MessageBindingProbe)Create(assembly.GetType("CefSharp.ModelBinding.IBinder", true)!, typeof(MessageBindingProbe));
        var set = type.GetMethod("SetBinder")!;
        var convert = type.GetMethod("ConvertMessageTo")!;
        set.Invoke(null, [binder]);
        var args = Activator.CreateInstance(type, null, null, binder.message);
        foreach (object expected in new object[] { 42, "bound" })
        {
            var actual = convert.MakeGenericMethod(expected.GetType()).Invoke(args, null);
            if (!Equals(expected, actual)) throw new InvalidDataException("Conversion");
        }
        try
        {
            convert.MakeGenericMethod(typeof(DateTime)).Invoke(args, null);
            throw new InvalidDataException("Expected binder failure");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is NotSupportedException { Message: "System.DateTime" }) { }
        if (!binder.requests.SequenceEqual(new[] { "System.Int32", "System.String", "System.DateTime" }))
            throw new InvalidDataException("Binding order");
        File.WriteAllText(output, JsonSerializer.Serialize(new
        {
            binder.requests,
            methods = new[] { set, convert }.ToDictionary(m => m.Name, m => $"CefSharp/0x{m.MetadataToken:x8}")
        }));
    }
}
