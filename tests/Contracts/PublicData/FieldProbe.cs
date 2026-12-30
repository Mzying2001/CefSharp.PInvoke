using System.Collections;
using System.Reflection;
using System.Text.Json;

internal static class FieldProbe
{
    public static void Run(string directory, string output)
    {
        var core = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.Core.dll")));
        var common = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var records = new List<object>();
        object Field(string owner, string name, object? instance = null)
        {
            var assembly = owner == "Core.ObjectFactory" ? core : common;
            var type = assembly.GetType("CefSharp." + owner, true)!;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var field = type.GetField(name, flags)!;
            var value = field.GetValue(instance) ?? throw new InvalidDataException(name);
            records.Add(new { type = type.FullName, name, value = value is string[] files ? string.Join(",", files) :
                value is Type target ? target.FullName : value.GetType().FullName });
            return value;
        }

        foreach (var (name, expected) in new[] { ("BrowserSetingsType", "BrowserSettings"), ("RequestContextType", "RequestContext") })
        {
            var t = (Type)Field("Core.ObjectFactory", name);
            if (t.FullName != "CefSharp.Core." + expected || t.Assembly.GetName().Name != "CefSharp.Core.Runtime")
                throw new InvalidDataException(name);
        }
        var dependencies = new Dictionary<string, string>
        {
            ["CefDependencies"] = "libcef.dll,icudtl.dat,v8_context_snapshot.bin",
            ["CefResources"] = "resources.pak,chrome_100_percent.pak,chrome_200_percent.pak",
            ["CefOptionalDependencies"] = "d3dcompiler_47.dll,chrome_elf.dll",
            ["CefSharpManagedDependencies"] = "CefSharp.Core.dll,CefSharp.dll",
            ["CefSharpArchSpecificDependencies"] = "CefSharp.Core.Runtime.dll",
            ["BrowserSubprocessDependencies"] = "CefSharp.BrowserSubprocess.Core.dll,CefSharp.dll,icudtl.dat,libcef.dll,Ijwhost.dll"
        };
        foreach (var (name, expected) in dependencies)
            if (!((string[])Field("DependencyChecker", name)).SequenceEqual(expected.Split(','))) throw new InvalidDataException(name);

        var mime = (Func<string, string>)Field("SchemeHandler.FolderSchemeHandlerFactory", "GetMimeTypeDelegate");
        var mappings = (IDictionary<string, string>)Field("Internals.MimeTypeMapping", "CustomMappings");
        if (mime(".txt") != "text/plain" || mappings.Count != 3 ||
            new[] { "woff2", "ttf", "otf" }.Any(k => mappings[k] != "font/" + k)) throw new InvalidDataException("MIME");
        foreach (var owner in new[] { "ModelBinding.DefaultBinder", "Internals.BrowserRefCounter" })
        {
            var singleton = Field(owner, "Instance");
            if (!ReferenceEquals(singleton, common.GetType("CefSharp." + owner)!.GetField("Instance")!.GetValue(null)))
                throw new InvalidDataException(owner);
        }
        if (!(bool)Field("Internals.PathCheck", "EnableAssert")) throw new InvalidDataException("Path checks");

        const string repository = "Internals.JavascriptObjectRepository";
        var repo = common.GetType("CefSharp." + repository, true)!;
        using var instance = (IDisposable)Activator.CreateInstance(repo)!;
        var objects = (IDictionary)Field(repository, "objects", instance);
        void Check(string key, bool bound, int count)
        {
            if (objects.Count != count || !Equals(repo.GetMethod("IsBound")!.Invoke(instance, [key]), bound) ||
                !Equals(repo.GetProperty("HasBoundObjects")!.GetValue(instance), count != 0))
                throw new InvalidDataException(key);
        }
        var methods = new List<MethodBase>
        {
            repo.GetConstructor(Type.EmptyTypes)!, repo.GetMethod("IsBound")!, repo.GetProperty("HasBoundObjects")!.GetMethod!
        };
        foreach (var name in new[] { "Settings", "NameConverter", "IsBrowserInitialized" })
        {
            var property = repo.GetProperty(name)!;
            var initial = property.GetValue(instance) ?? throw new InvalidDataException(name);
            methods.Add(property.GetMethod!);
            if (name == "Settings") continue;
            object changed = name == "IsBrowserInitialized" ? !(bool)initial :
                Activator.CreateInstance(common.GetType("CefSharp.JavascriptBinding.LegacyCamelCaseJavascriptNameConverter")!)!;
            property.SetValue(instance, changed);
            if (!Equals(property.GetValue(instance), changed)) throw new InvalidDataException(name);
            property.SetValue(instance, initial);
            if (!Equals(property.GetValue(instance), initial)) throw new InvalidDataException(name);
            methods.Add(property.SetMethod!);
        }
        Check("test", false, 0);
        var register = repo.GetMethod("Register")!;
        register.Invoke(instance, ["test", new Fixture(), null]);
        Check("test", true, 1);
        var id = objects.Keys.Cast<long>().Single();
        void Invoke(bool registered)
        {
            foreach (var name in new[] { "TryCallMethod", "TryCallMethodAsync" })
            {
                var method = repo.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)!;
                var result = method.Invoke(instance, [id, "read", Array.Empty<object>()])!;
                if (result is Task task)
                {
                    task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
                    result = task.GetType().GetProperty("Result")!.GetValue(task)!;
                }
                if (!Equals(result.GetType().GetProperty("Success")!.GetValue(result), registered) ||
                    (registered && !Equals(result.GetType().GetProperty("ReturnValue")!.GetValue(result), 42)))
                    throw new InvalidDataException(name + ": " + result.GetType().GetProperty("Exception")!.GetValue(result));
                if (registered) methods.Add(method);
            }
        }
        Invoke(true);
        var remove = repo.GetMethod("UnRegister")!;
        if (!Equals(remove.Invoke(instance, ["test"]), true) || !Equals(remove.Invoke(instance, ["test"]), false))
            throw new InvalidDataException("Unregister");
        Check("test", false, 0);
        Invoke(false);
        register.Invoke(instance, ["one", new Fixture(), null]);
        register.Invoke(instance, ["two", new Fixture(), null]);
        Check("two", true, 2);
        repo.GetMethod("UnRegisterAll")!.Invoke(instance, null);
        Check("one", false, 0);
        Check("two", false, 0);
        methods.AddRange([register, remove, repo.GetMethod("UnRegisterAll")!]);
        foreach (var method in methods)
            records.Add(new { type = repo.FullName, method.Name, id = $"CefSharp/0x{method.MetadataToken:x8}" });
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private sealed class Fixture
    {
        public int Read() => 42;
    }
}
