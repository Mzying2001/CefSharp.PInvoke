#if LIVE_PROTOCOL
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CefSharp;
using CefSharp.Internals;
using CefSharp.OffScreen;

internal static class RuntimeCleanupProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const string Address = "fixture://localhost/cleanup";
    private const string Agent = "CefSharpRuntimeFixture/1";

    private sealed class Scheme : ISchemeHandlerFactory
    {
        public TaskCompletionSource<string> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IResourceHandler Create(IBrowser browser, IFrame frame, string scheme, IRequest request)
        {
            if (scheme != "fixture" || request.Url != Address) return null!;
            Seen.TrySetResult(request.Url);
            return ResourceHandler.FromString("<!doctype html><main>runtime cleanup fixture</main>");
        }
    }

    internal static void Run(string output)
    {
        var runtime = typeof(CefWrapper).Assembly;
        Type Runtime(string name) => runtime.GetType("CefSharp.Core." + name, true)!;
        var factory = typeof(Request).Assembly.GetType("CefSharp.Core.ObjectFactory", true)!;
        object Create(string name) => factory.GetMethod("Create" + name)!.Invoke(null, null)!;
        var records = new List<object>();
        void Record(MethodBase method) => records.Add(new
        {
            type = method.DeclaringType!.FullName,
            name = method.Name,
            parameters = method.GetParameters().Select(p => p.ParameterType.Name)
        });
        MethodInfo Get(Type owner, string name, Type[] signature) =>
            owner.GetMethod(name, Declared, null, signature, null) ?? throw new MissingMethodException(owner.FullName, name);
        object? Call(Type owner, object? target, string name, Type[] signature, params object?[] args)
        {
            MethodBase method = name == ".ctor" ? owner.GetConstructor(Declared & ~BindingFlags.Static, null, signature, null)! : Get(owner, name, signature);
            var value = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target, args);
            Record(method);
            return value;
        }
        void Expect(object? value, object? expected)
        {
            if (!Equals(value, expected)) throw new InvalidDataException($"Expected {expected}, observed {value}");
        }
        void Reject(MethodInfo guard, object target, Func<Exception, bool> expected)
        {
            try { guard.Invoke(target, null); }
            catch (TargetInvocationException e) when (e.InnerException is { } inner && expected(inner))
            {
                Record(guard);
                return;
            }
            throw new InvalidDataException($"Expected rejection from {guard.Name}");
        }
        void Release(object target, string? property)
        {
            var owner = target.GetType();
            var state = property == null ? null : owner.GetProperty(property) ?? throw new MissingMemberException(owner.FullName, property);
            if (state != null) Expect(state.GetValue(target), false);
            GC.SuppressFinalize(target);
            Call(owner, target, "Dispose", [typeof(bool)], true);
            if (state != null) Expect(state.GetValue(target), true);
        }

        CefSharpSettings.ShutdownOnExit = false;
        var cef = Runtime("Cef");
        Expect(Call(cef, null, ".ctor", [])!.GetType(), cef);
        var settingsType = Runtime("CefSettingsBase");
        using var settings = (IDisposable)Activator.CreateInstance(settingsType)!;
        settingsType.GetProperty("RootCachePath")!.SetValue(settings,
            Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")));
        settingsType.GetProperty("WindowlessRenderingEnabled")!.SetValue(settings, true);
        var switches = (IDictionary<string, string>)Call(settingsType, settings, "get_CefCommandLineArgs", [])!;
        WindowsTestBrowserSettings.Apply(switches);
        switches["user-agent"] = Agent;
        var handler = new Scheme();
        var scheme = new CefCustomScheme { SchemeName = "fixture", IsStandard = true, IsSecure = true, SchemeHandlerFactory = handler };
        Call(settingsType, settings, "RegisterScheme", [typeof(CefCustomScheme)], scheme);
        var registered = (IEnumerable<CefCustomScheme>)Call(settingsType, settings, "get_CefCustomSchemes", [])!;
        Expect(registered.Single(s => s.SchemeName == "fixture"), scheme);

        Cef.EnableWaitForBrowsersToClose();
        Expect(Call(cef, null, "Initialize", [settingsType], settings), true);
        try
        {
            using (var view = new ChromiumWebBrowser(Address))
            {
                Expect(view.WaitForInitialLoadAsync().WaitAsync(Timeout).GetAwaiter().GetResult().Success, true);
                Expect(handler.Seen.Task.WaitAsync(Timeout).GetAwaiter().GetResult(), Address);
                var result = view.EvaluateScriptAsync("navigator.userAgent + ':' + document.querySelector('main').textContent")
                    .WaitAsync(Timeout).GetAwaiter().GetResult();
                if (!result.Success) throw new InvalidDataException(result.Message);
                Expect(result.Result, Agent + ":runtime cleanup fixture");
            }

            var wrapper = typeof(CefWrapper);
            var disposed = wrapper.GetField("_disposed", Declared)!;
            var checkDisposed = Get(wrapper, "ThrowIfDisposed", []);
            var checkThread = Get(wrapper, "ThrowIfExecutedOnNonCefUiThread", []);
            var request = Create("Request");
            Call(wrapper, request, "ThrowIfDisposed", []);
            Expect(disposed.GetValue(request), false);
            Reject(checkThread, request, e => e.Message.Contains("CEF UI thread", StringComparison.OrdinalIgnoreCase));
            Cef.UIThreadTaskFactory.StartNew(() => Call(wrapper, request, "ThrowIfExecutedOnNonCefUiThread", []))
                .WaitAsync(Timeout).GetAwaiter().GetResult();
            Release(request, "IsDisposed");
            Expect(disposed.GetValue(request), true);
            Reject(checkDisposed, request, e => e is ObjectDisposedException);
            records.Add(new { type = wrapper.FullName, field = disposed.Name });

            foreach (string name in new[] { "PostData", "PostDataElement", "DragData" })
            {
                var target = Create(name);
                Release(target, "IsDisposed");
            }
            Release(Activator.CreateInstance(Runtime("BrowserSettings"), [false])!, "IsDisposed");
            Release(Activator.CreateInstance(Runtime("RequestContext"))!, "IsDisposed");
            using var idleView = new ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
            var adapter = Activator.CreateInstance(Runtime("ManagedCefBrowserAdapter"), [idleView, true])!;
            Release(adapter, "IsDisposed");
            foreach (string name in new[] { "CefSettingsBase", "RequestContextSettings", "WindowInfo" })
            {
                var owner = Runtime(name);
                var publicInstance = Activator.CreateInstance(owner)!;
                Call(owner, publicInstance, "Dispose", []);
                Release(Activator.CreateInstance(owner)!, null);
            }

            foreach (string name in new[] { "Request", "PostData", "PostDataElement", "DragData" })
                Record(VerifyFinalizer(Runtime(name), () => Create(name)));
            foreach (string name in new[] { "CefSettingsBase", "RequestContextSettings", "WindowInfo", "RequestContext" })
                Record(VerifyFinalizer(Runtime(name), () => Activator.CreateInstance(Runtime(name))!));
            Record(VerifyFinalizer(Runtime("BrowserSettings"), () => Activator.CreateInstance(Runtime("BrowserSettings"), [false])!));
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static MethodInfo VerifyFinalizer(Type owner, Func<object> create)
    {
        var finalizer = owner.GetMethod("Finalize", Declared, null, Type.EmptyTypes, null)
            ?? throw new MissingMethodException(owner.FullName, "Finalize");
        var explicitRelease = Drop(create, owner, dispose: true);
        var implicitRelease = Drop(create, owner, dispose: false);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        // The first collection clears short references. The long reference survives
        // while the object is queued for finalization and until the next collection.
        if (explicitRelease.Short.IsAlive || explicitRelease.Long.IsAlive ||
            implicitRelease.Short.IsAlive || !implicitRelease.Long.IsAlive)
            throw new InvalidDataException($"Unexpected finalization state for {owner.FullName}");
        GC.Collect();
        if (implicitRelease.Long.IsAlive)
            throw new InvalidDataException($"Finalized object is still reachable: {owner.FullName}");
        return finalizer;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Short, WeakReference Long) Drop(Func<object> create, Type owner, bool dispose)
    {
        var target = create();
        if (target.GetType() != owner) throw new InvalidDataException($"Unexpected finalization target {target.GetType()}");
        if (dispose) ((IDisposable)target).Dispose();
        return (new WeakReference(target), new WeakReference(target, trackResurrection: true));
    }
}
#endif
