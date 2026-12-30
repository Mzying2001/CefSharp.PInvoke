using System.Reflection;
using System.Text.Json;

public class RuntimeObjectProbe : DispatchProxy
{
    private int changes;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "OnPreferenceChanged") changes++;
        return null;
    }

    public static void Verify(List<object> records)
    {
        Type Load(string lib, string name) =>
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, lib + ".dll")).GetType("CefSharp." + name, true)!;
        Type Common(string name) => Load("CefSharp", name);
        Type Facade(string name) => Load("CefSharp.Core", name);
        Type Runtime(string name) => Load("CefSharp.Core.Runtime", "Core." + name);
        object? Call(object instance, string name, params object?[] args)
        {
            var type = instance as Type ?? instance.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public;
            MethodBase method = name == ".ctor" ? type.GetConstructor(Type.EmptyTypes)! :
                type.GetMethods(flags).Single(m => m.Name == name && m.GetParameters().Length == args.Length);
            return InvokeMember(method, instance is Type ? null : instance, args);
        }
        object? InvokeMember(MethodBase method, object? target, params object?[] args)
        {
            var result = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target, args);
            records.Add(new { type = method.DeclaringType!.FullName, name = method.Name,
                parameters = method.GetParameters().Select(p => p.ParameterType.Name) });
            return result;
        }
        void Check(object obj, string name, object expected, params object?[] args)
        {
            var value = Call(obj, name, args);
            if (!Equals(value, expected)) throw new InvalidDataException($"{name}: {value} vs {expected}");
        }

        var factory = Facade("Core.ObjectFactory");
        foreach (var name in new[] { "Request", "PostData", "PostDataElement", "DragData" })
        {
            var fromFactory = (IDisposable)Call(factory, "Create" + name)!;
            using var fromFacade = (IDisposable)Call(Facade(name), "Create")!;
            if (fromFactory.GetType() != Runtime(name) || fromFacade.GetType() != Runtime(name))
                throw new InvalidDataException(name);
            if (name != "DragData")
            {
                using var wrapper = (IDisposable)Call(Facade(name), ".ctor")!;
                if (wrapper.GetType().GetProperty("IsReadOnly")!.GetValue(wrapper) is not false)
                    throw new InvalidDataException(name);
            }
            Check(fromFactory, "get_IsDisposed", false);
            Call(fromFactory, "Dispose");
            Check(fromFactory, "get_IsDisposed", true);
        }
        var settings = (IDisposable)Call(factory, "CreateBrowserSettings", false)!;
        Check(settings, "get_AutoDispose", false);
        Check(settings, "UnWrap", settings);
        Check(settings, "get_IsDisposed", false);
        Call(settings, "Dispose");
        Check(settings, "get_IsDisposed", true);

        using var panel = new Panel { Size = new Size(324, 217) };
        using var info = (IDisposable)Call(factory, "CreateWindowInfo")!;
        Check(info, "UnWrap", info);
        Call(info, "SetAsChild", panel.Handle);
        Check(info, "get_Width", panel.ClientSize.Width);
        Check(info, "get_Height", panel.ClientSize.Height);
        var rect = Activator.CreateInstance(Common("Structs.Rect"), 7, 9, 51, 43)!;
        Call(info, "SetAsChild", panel.Handle, rect);
        Check(info, "get_X", 7);
        Check(info, "get_Width", 51);
        Call(info, "SetAsChild", panel.Handle, 5, 10, 78, 52);
        Check(info, "get_Y", 10);
        Check(info, "get_Height", 42);
        Call(info, "SetAsPopup", panel.Handle, "popup");
        Check(info, "get_WindowName", "popup");
        Call(info, "SetAsWindowless", panel.Handle);
        Check(info, "get_WindowlessRenderingEnabled", true);
        Check(info, "get_ParentWindowHandle", panel.Handle);


        var ui = (TaskFactory)Facade("Cef").GetProperty("UIThreadTaskFactory")!.GetValue(null)!;
        var timeout = TimeSpan.FromSeconds(10);
        var context = Runtime("RequestContext");
        using var original = (IDisposable)Call(context, ".ctor")!;
        var shared = (IDisposable)Call(context, "CreateContext", original, null)!;
        Check(original, "IsSharingWith", true, shared);
        var contexts = new List<IDisposable>();
        foreach (var owner in new[] { context, Facade("RequestContext") })
        foreach (var ctor in owner.GetConstructors().OrderBy(c => c.ToString(), StringComparer.Ordinal))
        {
            var parameters = ctor.GetParameters();
            // Pass a fresh settings instance to each constructor.
            var args = parameters.Select(p => p.ParameterType.Name switch
            {
                "IRequestContext" => original,
                "RequestContextSettings" => Activator.CreateInstance(p.ParameterType) ?? throw new InvalidDataException(p.Name),
                "IRequestContextHandler" => Create(p.ParameterType, typeof(ControlProbe.Handler)),
                _ => throw new InvalidDataException(p.Name)
            }).ToArray();
            var created = ui.StartNew(() => (IDisposable)InvokeMember(ctor, null, args)!).WaitAsync(timeout).GetAwaiter().GetResult();
            contexts.Add(created);
            var inner = created.GetType().GetMethod("UnWrap")!.Invoke(created, null)!;
            Check(inner, "IsSharingWith", args.Contains(original), original);
        }

        var builderType = Facade("RequestContextBuilder");
        var builder = Call(factory, "ConfigureRequestContext")!;
        Check(builder, "WithSharedSettings", builder, original);
        using var built = (IDisposable)Call(builder, "Create")!;
        Check(original, "IsSharingWith", true, built);
        var configured = Call(Facade("RequestContext"), "Configure")!;
        Check(configured, "WithPreference", configured, "intl.accept_languages", "de-DE");
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var action = typeof(Action<>).MakeGenericType(Common("IRequestContext"));
        Action<object> initialized = _ => ready.TrySetResult(true);
        Check(configured, "OnInitialize", configured, initialized.Method.CreateDelegate(action, initialized.Target));
        using var isolated = (IDisposable)Call(configured, "Create")!;
        ready.Task.WaitAsync(timeout).GetAwaiter().GetResult();
        var isolatedCore = isolated.GetType().GetMethod("UnWrap")!.Invoke(isolated, null)!;
        ui.StartNew(() => Check(isolatedCore, "GetPreference", "de-DE", "intl.accept_languages"))
            .WaitAsync(timeout).GetAwaiter().GetResult();
        Check(original, "IsSharingWith", false, isolated);
        var fresh = Call(builderType, ".ctor")!;
        Check(fresh, "WithCachePath", fresh, "");
        using var transient = (IDisposable)Call(fresh, "Create")!;
        Check(original, "IsSharingWith", false, transient);
        Check(original, "UnWrap", original);
        Check(original, "get_IsGlobal", false);
        Check(original, "get_CachePath", "");
        Check(original, "IsSame", true, original);
        Check(original, "IsSame", true, shared);
        Check(original, "ClearSchemeHandlerFactories", true);
        foreach (var method in new[] { "GetCookieManager", "ClearCertificateExceptions", "ClearHttpAuthCredentials", "ClearHttpCache", "CloseAllConnections" })
        {
            using var done = (IDisposable)Activator.CreateInstance(Common("TaskCompletionCallback"))!;
            using var manager = Call(original, method, done) as IDisposable;
            var task = (Task<bool>)done.GetType().GetProperty("Task")!.GetValue(done)!;
            if (!task.WaitAsync(timeout).GetAwaiter().GetResult() || method == "GetCookieManager" && manager == null)
                throw new InvalidDataException(method);
        }
        ui.StartNew(() =>
        {
            const string key = "intl.accept_languages";
            Check(original, "HasPreference", true, key);
            Check(original, "CanSetPreference", true, key);
            Check(original, "HasPreference", false, "fixture.absent");
            var initial = Call(original, "GetPreference", key)!;
            var observer = (RuntimeObjectProbe)Create(context.GetMethod("AddPreferenceObserver")!.GetParameters()[1].ParameterType, typeof(RuntimeObjectProbe));
            using var registration = (IDisposable)Call(original, "AddPreferenceObserver", key, observer)!;
            Check(original, "SetPreference", true, key, "fr-CA", null);
            Check(original, "GetPreference", "fr-CA", key);
            var prefs = (IDictionary<string, object>)Call(original, "GetAllPreferences", true)!;
            if (prefs.Count == 0) throw new InvalidDataException("Preferences");
            registration.Dispose();
            Check(original, "SetPreference", true, key, initial, null);
            if (observer.changes != 1) throw new InvalidDataException("Observer");
            const string site = "https://fixture.invalid/";
            var images = Enum.Parse(Common("Enums.ContentSettingTypes"), "Images");
            var block = Enum.Parse(Common("Enums.ContentSettingValues"), "Block");
            var before = Call(original, "GetContentSetting", site, site, images)!;
            Call(original, "SetContentSetting", site, site, images, block);
            Check(original, "GetWebsiteSetting", Convert.ToInt32(block), site, site, images);
            Call(original, "SetWebsiteSetting", site, site, images, Convert.ToInt32(before));
            Check(original, "GetContentSetting", before, site, site, images);
        }).WaitAsync(timeout).GetAwaiter().GetResult();
        foreach (var entry in contexts) entry.Dispose();
        Call(shared, "Dispose");
        Check(shared, "get_IsDisposed", true);
    }
}
