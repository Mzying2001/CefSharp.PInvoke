using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;

internal static class ControlProbe
{
    public class Handler : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType.IsValueType && method.ReturnType != typeof(void)
                ? Activator.CreateInstance(method.ReturnType) : null;
    }

    public static void Run(string output, string mode)
    {
        var thread = new Thread(() =>
        {
            try { Verify(output, mode); }
            catch (Exception ex)
            {
                File.WriteAllText(output + ".error", ex.ToString());
                Environment.ExitCode = 1;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static Type Load(string library, string name) =>
        Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll")).GetType(name, true)!;

    private static void Verify(string output, string mode)
    {
        var cef = Load("CefSharp.Core", "CefSharp.Cef");
        var settings = Load("CefSharp.Wpf", "CefSharp.Wpf.CefSettings");
        using var config = (IDisposable)Activator.CreateInstance(settings)!;
        var profile = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N"));
        settings.GetProperty("RootCachePath")!.SetValue(config, profile);
        if (mode == "--render-handlers")
        {
            settings.GetProperty("MultiThreadedMessageLoop")!.SetValue(config, false);
            var switches = (IDictionary<string, string>)settings.GetProperty("CefCommandLineArgs")!.GetValue(config)!;
            WindowsTestBrowserSettings.Apply(switches);
        }
        var initialize = cef.GetMethods().Single(m => m.Name == "Initialize" && m.GetParameters().Length == 1);
        if (!Equals(initialize.Invoke(null, [config]), true)) throw new InvalidOperationException("CEF initialization");
        var records = new List<object>();
        try
        {
            if (mode == "--objects") RuntimeObjectProbe.Verify(records);
            else if (mode == "--render-handlers") RenderHandlerProbe.Verify(records);
            else if (mode == "--native-windows") NativeWindowProbe.Verify(records);
#if LIVE_PROTOCOL
            else if (mode == "--host-control") HostControlProbe.Verify(records);
            else if (mode == "--accessibility") AccessibilityProbe.Verify(records);
#endif
            else if (mode == "--payloads") PayloadProbe.Verify(records);
            else VerifyControls(records);
        }
        finally
        {
            cef.GetMethod("Shutdown", Type.EmptyTypes)!.Invoke(null, null);
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void VerifyControls(List<object> records)
    {
        foreach (var kind in new[] { "WinForms", "Wpf", "Wpf.HwndHost", "OffScreen" })
        {
            var library = "CefSharp." + kind.Split('.')[0];
            var type = Load(library, "CefSharp." + kind + ".ChromiumWebBrowser");
            var ctor = kind == "OffScreen"
                ? type.GetConstructors().Single(c => c.GetParameters()[0].ParameterType == typeof(string))
                : type.GetConstructor(Type.EmptyTypes)!;
            using var browser = (IDisposable)ctor.Invoke(kind == "OffScreen"
                ? ["about:blank", null, null, false, null, true] : []);
            void Record(MethodBase method) => records.Add(new
            {
                type = type.FullName, method.Name, id = $"{library}/0x{method.MetadataToken:x8}"
            });
            Record(ctor);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            int handlers = 0, events = 0;
            foreach (var p in type.GetProperties(flags))
            {
                if (p.SetMethod?.IsPublic != true || p.GetMethod?.IsPublic != true || !p.PropertyType.IsInterface ||
                    !(p.Name.EndsWith("Handler", StringComparison.Ordinal) || p.Name == "ResourceRequestHandlerFactory")) continue;
                var initial = p.GetValue(browser);
                var handler = DispatchProxy.Create(p.PropertyType, typeof(Handler));
                foreach (var value in new[] { handler, initial })
                {
                    p.SetValue(browser, value);
                    if (!ReferenceEquals(p.GetValue(browser), value)) throw new InvalidDataException(type.Name + "." + p.Name);
                }
                Record(p.SetMethod);
                Record(p.GetMethod);
                handlers++;
            }
            foreach (var e in type.GetEvents(flags))
            {
                var field = type.GetField(e.Name, BindingFlags.NonPublic | BindingFlags.Instance);
                var signature = e.EventHandlerType!;
                if (field?.FieldType != signature) continue;
                var parameters = signature.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType));
                var listener = Expression.Lambda(signature, Expression.Empty(), parameters).Compile();
                var initial = (Delegate?)field.GetValue(browser);
                e.AddEventHandler(browser, listener);
                if (!Equals(field.GetValue(browser), Delegate.Combine(initial, listener))) throw new InvalidDataException(e.Name);
                e.RemoveEventHandler(browser, listener);
                if (!Equals(field.GetValue(browser), initial)) throw new InvalidDataException(e.Name);
                Record(e.AddMethod!);
                Record(e.RemoveMethod!);
                events++;
            }
            var expected = kind switch
            {
                "Wpf" => (20, 12),
                "OffScreen" => (19, 11),
                _ => (17, 9)
            };
            if ((handlers, events) != expected) throw new InvalidDataException($"{kind}: {handlers}, {events}");
        }
    }
}
