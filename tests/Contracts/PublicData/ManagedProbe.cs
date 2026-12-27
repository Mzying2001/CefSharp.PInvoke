using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.Json;

public class ManagedProbe : DispatchProxy
{
    public static void Run(string directory, string outputPath)
    {
        string path = Path.GetFullPath(directory);
        Assembly Load(string name) => AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(path, name + ".dll"));
        AssemblyLoadContext.Default.Resolving += (_, n) => File.Exists(Path.Combine(path, n.Name + ".dll")) ? Load(n.Name!) : null;
        DomainProbe.Run(Load("CefSharp"), Load("CefSharp.Core"), Path.Combine(Path.GetDirectoryName(outputPath)!, "domains.json"));
        ModelProbe.Run(Load("CefSharp"), Path.Combine(Path.GetDirectoryName(outputPath)!, "models.json"));
        var rows = new List<object>();
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("TestHandlers"), AssemblyBuilderAccess.Run).DefineDynamicModule("Tests");
        static string Id(MethodBase method) => $"{method.Module.Assembly.GetName().Name}/0x{method.MetadataToken:x8}";
        bool active = false;
        object? Value(Type t, int index, int mask)
        {
            if (t.IsByRef) return Value(t.GetElementType()!, index, mask);
            if (t == typeof(bool)) return (mask & (1 << index)) != 0;
            if (t == typeof(string) || t == typeof(object)) return "sample-" + index;
            if (t == typeof(int)) return 120 + index;
            if (t == typeof(Exception)) return new Exception("test");
            if (t == typeof(IList<string>)) return new List<string> { "x", "y" };
            if (t == typeof(IntPtr)) return new IntPtr(1024 + index);
            if (t.FullName == "CefSharp.Structs.Rect") return Activator.CreateInstance(t, 3, 4, 5, 6);
            if (t.IsEnum) return Enum.GetValues(t).GetValue(1);
            if (t.IsInterface && t.Namespace!.StartsWith("CefSharp"))
            {
                var stub = (ManagedProbe)DispatchProxy.Create(t, typeof(ManagedProbe));
                stub.Active = active;
                return stub;
            }
            return t.IsValueType ? Activator.CreateInstance(t) : null;
        }
        static string? Show(object? x) => x switch
        {
            ManagedProbe stub => stub.GetType().GetInterfaces().Last().Name,
            IList<string> list => string.Join(",", list),
            { } when x.GetType().FullName == "CefSharp.Structs.Rect" =>
                JsonSerializer.Serialize(x, new JsonSerializerOptions { IncludeFields = true }),
            _ => x?.ToString()
        };

        void CheckEvent(Type t)
        {
            foreach (var ctor in t.GetConstructors().Where(c => c.GetParameters().Length > 0))
            {
                var parameters = ctor.GetParameters();
                int bits = parameters.Select((p, i) => p.ParameterType == typeof(bool) ? 1 << i : 0).Sum();
                for (int mask = 0; mask <= bits; mask++)
                {
                    if ((mask & ~bits) != 0) continue;
                    var input = parameters.Select((p, i) => Value(p.ParameterType, i, mask)).ToArray();
                    var instance = ctor.Invoke(input);
                    var output = new Dictionary<string, string?>();
                    var accessors = new Dictionary<string, string>();
                    foreach (var p in t.GetProperties(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (p.GetMethod?.IsPublic != true) continue;
                        var v = p.GetValue(instance);
                        output[p.Name] = Show(v);
                        accessors[p.GetMethod.Name] = Id(p.GetMethod);
                        if (p.SetMethod?.IsPublic == true && v is bool or int)
                        {
                            object changed = v is bool b ? !b : (int)v + 1;
                            p.SetValue(instance, changed);
                            accessors[p.SetMethod.Name] = Id(p.SetMethod);
                            if (!Equals(changed, p.GetValue(instance))) throw new InvalidDataException(p.Name);
                            output[p.Name + "Changed"] = Show(p.GetValue(instance));
                        }
                    }
                    (instance as IDisposable)?.Dispose();
                    if ((t.Name is "FrameLoadEndEventArgs" or "FrameLoadStartEventArgs") &&
                        output["Url"] != (active ? "https://example.invalid/test" : null))
                        throw new InvalidDataException(t.Name);
                    rows.Add(new { active, type = t.FullName, mask, output, constructor = Id(ctor), accessors, calls = input.OfType<ManagedProbe>().SelectMany(x => x.Calls).ToArray() });
                }
            }
        }

        void CheckHandler(Type t)
        {
            Type implementation = t;
            if (t.IsAbstract)
            {
                var builder = module.DefineType("Test" + active + t.Name, TypeAttributes.Public, t);
                builder.DefineDefaultConstructor(MethodAttributes.Public);
                implementation = builder.CreateType()!;
            }
            foreach (var i in t.GetInterfaces().Where(i => i.Namespace == "CefSharp"))
                foreach (var method in i.GetMethods())
                {
                    var target = t.GetMethod(method.Name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                        null, method.GetParameters().Select(p => p.ParameterType).ToArray(), null)
                        ?? throw new MissingMethodException(t.FullName, method.Name);
                    object Observe(MethodInfo entry)
                    {
                        var handler = Activator.CreateInstance(implementation)!;
                        var input = method.GetParameters().Select((p, j) => Value(p.ParameterType, j, active ? -1 : 0)).ToArray();
                        string? result = Show(entry.Invoke(handler, input));
                        (handler as IDisposable)?.Dispose();
                        return new
                        {
                            result,
                            byref = method.GetParameters().Where(p => p.ParameterType.IsByRef).Select(p => Show(input[p.Position])).ToArray(),
                            calls = input.OfType<ManagedProbe>().SelectMany(x => x.Calls).ToArray()
                        };
                    }
                    rows.Add(new
                    {
                        active,
                        type = t.FullName,
                        method = method.Name,
                        implementation = Id(target),
                        constructor = Id(t.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                            null, Type.EmptyTypes, null)!),
                        dispatch = Observe(method),
                        direct = Observe(target)
                    });
                }
        }

        foreach (bool flag in new[] { false, true })
        {
            active = flag;
            foreach (string file in new[] { "CefSharp", "CefSharp.Core", "CefSharp.Wpf", "CefSharp.OffScreen" })
            {
                var assembly = Load(file);
                foreach (var t in assembly.GetExportedTypes().OrderBy(t => t.FullName))
                {
                    if (t.Name.EndsWith("EventArgs", StringComparison.Ordinal))
                        CheckEvent(t);
                    if (t.Namespace == "CefSharp.Handler" && t.Name.EndsWith("Handler", StringComparison.Ordinal))
                        CheckHandler(t);
                }
            }
        }

        if (rows.Count != 206) throw new InvalidDataException($"Expected 206 managed observations, found {rows.Count}.");
        File.WriteAllText(outputPath, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    }

    private bool Active;
    private readonly List<string> Calls = new();

    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
        Calls.Add(m!.Name);
        if (m.ReturnType == typeof(bool)) return Active;
        if (m.ReturnType == typeof(string)) return "https://example.invalid/test";
        return m.ReturnType != typeof(void) && m.ReturnType.IsValueType ? Activator.CreateInstance(m.ReturnType) : null;
    }
}
