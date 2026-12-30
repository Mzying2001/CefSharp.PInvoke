using System.Reflection;
using System.Text.Json;

internal static class DomainProbe
{
    public static void Run(Assembly api, Assembly core, string output)
    {
        var client = core.GetType("CefSharp.DevTools.DevToolsClient", true)!;
        var transport = core.GetType("CefSharp.DevTools.IDevToolsClient", true)!;
        var browser = api.GetType("CefSharp.IBrowser", true)!;
        var factory = client.GetConstructor([browser])!;
        using var first = (IDisposable)factory.Invoke([DispatchProxy.Create(browser, typeof(ManagedProbe))]);
        using var second = (IDisposable)factory.Invoke([DispatchProxy.Create(browser, typeof(ManagedProbe))]);
        var records = new List<object>();
        foreach (var p in client.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
        {
            var ctor = p.PropertyType.GetConstructor([transport]);
            if (ctor == null) continue;
            var left = p.GetValue(first);
            var right = p.GetValue(second);
            if (left == null || left.GetType() != p.PropertyType || right == null ||
                ReferenceEquals(left, right) || !ReferenceEquals(left, p.GetValue(first)))
                throw new InvalidDataException(p.Name);
            var probe = DispatchProxy.Create(transport, typeof(ProtocolProbe));
            if (ctor.Invoke([probe]).GetType() != p.PropertyType) throw new InvalidDataException(p.Name);
            records.Add(new
            {
                property = p.Name, type = p.PropertyType.FullName,
                factory = Id(factory), getter = Id(p.GetMethod!), constructor = Id(ctor)
            });
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string Id(MethodBase method) => $"{method.Module.Assembly.GetName().Name}/0x{method.MetadataToken:x8}";
}
