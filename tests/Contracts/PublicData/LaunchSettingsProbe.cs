using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;

internal static class LaunchSettingsProbe
{
    public static void Run(string directory, string output)
    {
        Type Load(string name, string library = "CefSharp") =>
            Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, library + ".dll"))).GetType("CefSharp." + name, true)!;
        var rows = new List<object>();
        void Record(MethodBase method, object? value) => rows.Add(new
        {
            type = method.DeclaringType!.FullName, method.Name, value,
            id = $"{method.Module.Assembly.GetName().Name}/0x{method.MetadataToken:x8}"
        });

        var proxyCtor = Load("ProxyOptions").GetConstructors().Single();
        var proxy = proxyCtor.Invoke(["127.0.0.1", "8080", "example", "fixture", "localhost"]);
        Record(proxyCtor, null);
        var credentials = proxy.GetType().GetMethod("HasUsernameAndPassword")!;
        foreach (var (name, expected) in new[] { ("IP", "127.0.0.1"), ("Port", "8080"), ("Username", "example"),
            ("Password", "fixture"), ("BypassList", "localhost") })
        {
            var p = proxy.GetType().GetProperty(name)!;
            if (!Equals(p.GetValue(proxy), expected)) throw new InvalidDataException(name);
            Record(p.GetMethod!, expected);
            if (name is not ("Username" or "Password")) continue;
            foreach (var value in new[] { "", expected })
            {
                p.SetValue(proxy, value);
                var hasBoth = credentials.Invoke(proxy, null);
                if (!Equals(p.GetValue(proxy), value) || !Equals(hasBoth, value.Length > 0)) throw new InvalidDataException(name);
                Record(p.SetMethod!, value);
                Record(credentials, hasBoth);
            }
        }

        foreach (var p in Load("CefSharpSettings").GetProperties(BindingFlags.Static | BindingFlags.Public))
        {
            var original = p.GetValue(null);
            object alternate = p.Name switch
            {
                "Proxy" => proxy,
                "RuntimeStyle" => Enum.GetValues(Nullable.GetUnderlyingType(p.PropertyType)!).Cast<object>().First(x => !Equals(x, original)),
                _ => !(bool)original!
            };
            try
            {
                p.SetValue(null, alternate);
                if (!Equals(p.GetValue(null), alternate)) throw new InvalidDataException(p.Name);
                Record(p.SetMethod!, alternate == proxy ? "fixture" : alternate);
            }
            finally { p.SetValue(null, original); }
            if (!Equals(p.GetValue(null), original)) throw new InvalidDataException(p.Name);
            Record(p.GetMethod!, original);
        }

        var binding = Activator.CreateInstance(Load("JavascriptBinding.JavascriptBindingSettings"))!;
        var hasOrigins = binding.GetType().GetMethod("HasJavascriptBindingApiAllowOrigins")!;
        foreach (var origins in new[] { Array.Empty<string>(), new[] { "https://example.invalid" } })
        {
            binding.GetType().GetProperty("JavascriptBindingApiAllowOrigins")!.SetValue(binding, origins);
            var result = hasOrigins.Invoke(binding, null);
            if (!Equals(result, origins.Length > 0)) throw new InvalidDataException(hasOrigins.Name);
            Record(hasOrigins, result);
        }

        var create = Load("BrowserSettings", "CefSharp.Core").GetMethod("Create")!;
        foreach (bool auto in new[] { false, true })
        {
            using var options = (IDisposable)create.Invoke(null, [auto])!;
            if (!Equals(options.GetType().GetProperty("AutoDispose")!.GetValue(options), auto)) throw new InvalidDataException("AutoDispose");
            Record(create, auto);
        }

        var settings = Load("OffScreen.CefSettings", "CefSharp.OffScreen");
        var baseType = settings.BaseType!;
        var baseCtor = baseType.GetConstructor(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
            null, Type.EmptyTypes, null)!;
        var builder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SettingsFixture"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Fixture").DefineType("MinimalSettings", TypeAttributes.Public, baseType);
        builder.DefineDefaultConstructor(MethodAttributes.Public);
        using (var minimal = (IDisposable)Activator.CreateInstance(builder.CreateType()!)!)
        {
            if (!Equals(baseType.GetProperty("IsDisposed")!.GetValue(minimal), false) ||
                baseType.GetProperty("CefCommandLineArgs")!.GetValue(minimal) == null ||
                ((IEnumerable)baseType.GetProperty("CefCustomSchemes")!.GetValue(minimal)!).Cast<object>().Any())
                throw new InvalidDataException(baseType.FullName);
            Record(baseCtor, "live");
        }
        var schemeType = Load("CefCustomScheme");
        var ctor = schemeType.GetConstructors().Single(c => c.GetParameters().Length == 2);
        var flags = Enum.Parse(ctor.GetParameters()[1].ParameterType, "Standard, Secure");
        var scheme = ctor.Invoke(["example", flags]);
        Record(ctor, flags);
        var optionsProperty = schemeType.GetProperty("Options")!;
        if (!Equals(optionsProperty.GetValue(scheme), flags)) throw new InvalidDataException("Scheme options");
        Record(optionsProperty.GetMethod!, flags);
        foreach (var name in new[] { "DisableGpuAcceleration", "EnablePrintPreview", "SetOffScreenRenderingBestPerformanceArgs", "EnableAudio" })
        {
            var instance = (IDisposable)Activator.CreateInstance(settings)!;
            var disposed = settings.GetProperty("IsDisposed")!;
            if (!Equals(disposed.GetValue(instance), false)) throw new InvalidDataException("Disposed on creation");
            try
            {
                var register = settings.GetMethod("RegisterScheme")!;
                register.Invoke(instance, [scheme]);
                var schemes = settings.GetProperty("CefCustomSchemes")!;
                if (((IEnumerable)schemes.GetValue(instance)!).Cast<object>().Single() != scheme)
                    throw new InvalidDataException("Scheme registration");
                Record(register, "example");
                Record(schemes.GetMethod!, 1);
                var args = settings.GetProperty("CefCommandLineArgs")!;
                KeyValuePair<string, string>[] Snapshot() =>
                    ((IEnumerable<KeyValuePair<string, string>>)args.GetValue(instance)!).OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
                var before = Snapshot();
                var method = settings.GetMethod(name)!;
                method.Invoke(instance, null);
                var after = Snapshot();
                var expected = before.ToDictionary(x => x.Key, x => x.Value);
                switch (name)
                {
                    case "EnableAudio":
                        if (!expected.Remove("mute-audio")) throw new InvalidDataException(name);
                        break;
                    case "EnablePrintPreview":
                        expected.Add("enable-print-preview", "");
                        break;
                    case "SetOffScreenRenderingBestPerformanceArgs":
                        expected.Add("disable-gpu-compositing", "");
                        goto case "DisableGpuAcceleration";
                    case "DisableGpuAcceleration":
                        expected.Add("disable-gpu", "");
                        break;
                }
                if (!expected.OrderBy(x => x.Key, StringComparer.Ordinal).SequenceEqual(after))
                    throw new InvalidDataException(name);
                Record(args.GetMethod!, before);
                Record(method, after);
            }
            finally { instance.Dispose(); }
            if (!Equals(disposed.GetValue(instance), true)) throw new InvalidDataException("Still live");
            Record(settings.GetMethod("Dispose", Type.EmptyTypes)!, true);
            Record(disposed.GetMethod!, true);
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }
}
