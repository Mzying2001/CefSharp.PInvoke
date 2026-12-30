using System.Reflection;
using System.Text.Json;

internal static class SettingsProbe
{
    public static void Run(string directory, string output)
    {
        var rows = new List<object>();
        Assembly Load(string name) => Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, name + ".dll")));
        var common = Load("CefSharp.Core");
        var runtime = Load("CefSharp.Core.Runtime");
        foreach (string name in new[] { "BrowserSettings", "RequestContextSettings", "CefSettingsBase", "WindowInfo" })
        {
            Check(runtime.GetType("CefSharp.Core." + name, true)!);
            if (name != "CefSettingsBase") Check(common.GetType("CefSharp." + name, true)!);
        }
        foreach (string host in new[] { "OffScreen", "WinForms", "Wpf", "Wpf.HwndHost" })
        {
            Check(Load("CefSharp." + host.Split('.')[0]).GetType("CefSharp." + host + ".CefSettings", true)!);
        }
        if (rows.Count != 290) throw new InvalidDataException($"Expected 290 settings observations, found {rows.Count}");
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
        Console.WriteLine($"{rows.Count} settings observations");

        void Check(Type type)
        {
            foreach (var ctor in type.GetConstructors().OrderBy(c => c.GetParameters().Length))
            {
                var parameters = ctor.GetParameters();
                if (parameters.Length == 0) Exercise(ctor, []);
                else if (parameters.Length == 1 && parameters[0].ParameterType == typeof(bool))
                {
                    Exercise(ctor, [false]);
                    Exercise(ctor, [true]);
                }
                else throw new InvalidDataException(type.FullName);
            }
        }

        void Exercise(ConstructorInfo ctor, object[] args)
        {
            var left = ctor.Invoke(args);
            var right = ctor.Invoke(args);
            using var leftOwner = left as IDisposable;
            using var rightOwner = right as IDisposable;
            if (ReferenceEquals(left, right)) throw new InvalidDataException(ctor.ToString());
            var type = left.GetType();
            foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (p.GetMethod?.IsPublic != true || p.SetMethod?.IsPublic != true) continue;
                var initial = p.GetValue(left);
                var value = Alternate(p.PropertyType, initial);
                p.SetValue(left, value);
                var changed = p.GetValue(left);
                if (!Equals(changed, value) || Equals(changed, initial) || !Equals(p.GetValue(right), initial))
                    throw new InvalidDataException(type.FullName + "." + p.Name);
                p.SetValue(left, initial);
                if (!Equals(initial, p.GetValue(left))) throw new InvalidDataException(p.Name + " restore");
                rows.Add(new
                {
                    type = type.FullName, args, owner = p.DeclaringType!.FullName, property = p.Name,
                    initial = Show(initial), changed = Show(changed), restored = Show(p.GetValue(left)),
                    constructor = Id(ctor), getter = Id(p.GetMethod), setter = Id(p.SetMethod)
                });
            }

            if (type.Name == "BrowserSettings")
            {
                var disposed = type.GetProperty("IsDisposed")!;
                var auto = type.GetProperty("AutoDispose")!;
                if (!Equals(auto.GetValue(left), args.Length == 1 && (bool)args[0]) ||
                    !ReferenceEquals(type.GetMethod("UnWrap")!.Invoke(left, null), left) ||
                    !Equals(disposed.GetValue(left), false))
                    throw new InvalidDataException(type.FullName + " construction");
                leftOwner!.Dispose();
                leftOwner.Dispose();
                if (!Equals(disposed.GetValue(left), true) || !Equals(disposed.GetValue(right), false))
                    throw new InvalidDataException(type.FullName + " disposal");
            }
        }
    }

    private static object? Show(object? value) => value is IntPtr pointer ? pointer.ToInt64() : value;

    private static string Id(MethodBase method) => $"{method.Module.Assembly.GetName().Name}/0x{method.MetadataToken:x8}";

    private static object Alternate(Type type, object? initial)
    {
        if (type == typeof(string)) return "example";
        if (type == typeof(int)) return 43;
        if (type == typeof(uint)) return 0xff123456u;
        if (type == typeof(bool)) return !(bool)initial!;
        if (type == typeof(IntPtr)) return new IntPtr(137);
        if (type.IsEnum) return Enum.GetValues(type).Cast<object>().First(v => !v.Equals(initial));
        throw new InvalidDataException(type.FullName);
    }
}
