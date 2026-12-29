#if LIVE_PROTOCOL
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using CefSharp;
using CefSharp.Callback;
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
            var adapterType = Runtime("ManagedCefBrowserAdapter");
            Record(VerifyFinalizer(adapterType, () =>
            {
                // The native client holds a GC root to the adapter. Release the client
                // via the protected hook without suppressing the CLR finalizer.
                var candidate = Activator.CreateInstance(adapterType, [idleView, true])!;
                Get(adapterType, "Dispose", [typeof(bool)]).Invoke(candidate, [true]);
                Expect(adapterType.GetProperty("IsDisposed")!.GetValue(candidate), true);
                return candidate;
            }));
            Record(VerifyFinalizer(typeof(ChromiumWebBrowser), () =>
            {
                var idle = new ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
                // The native client roots its control until the adapter is released.
                var field = typeof(ChromiumWebBrowser).GetField("managedCefBrowserAdapter", Declared)!;
                ((IDisposable)field.GetValue(idle)!).Dispose();
                Cef.RemoveDisposable(idle);
                return idle;
            }));
            VerifyFacadeHelpers(records);
            var monitor = VerifyParentProcessMonitor();
            Record(monitor);
            records.Add(new { type = monitor.DeclaringType!.FullName });
            Record(VerifySelfHostConstruction());
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static MethodInfo ParentMonitorMethod => typeof(IRequest).Assembly
        .GetType("CefSharp.Internals.ParentProcessMonitor", true)!
        .GetMethod("StartMonitorTask", [typeof(int)])!;

    internal static void WaitForParentExit(int pid)
    {
        ParentMonitorMethod.Invoke(null, [pid]);
        Console.WriteLine("Monitoring");
        Thread.Sleep(Timeout);
        Environment.ExitCode = 2;
    }

    private static Type SelfHostType => typeof(Request).Assembly.GetType("CefSharp.BrowserSubprocess.SelfHost", true)!;

    internal static void CheckSelfHostPrimaryProcess()
    {
        var owner = SelfHostType;
        var instance = owner.GetConstructor(Type.EmptyTypes)!.Invoke(null);
        var result = owner.GetMethod("Main", [typeof(string[])])!.Invoke(null, [Array.Empty<string>()]);
        if (instance.GetType() != owner || result is not -1)
            throw new InvalidDataException("Unexpected SelfHost primary process result");
    }

    private static ProcessStartInfo StartInfo(string mode)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(RuntimeCleanupProbe).Assembly.Location);
        info.ArgumentList.Add(mode);
        return info;
    }

    private static ConstructorInfo VerifySelfHostConstruction()
    {
        using var child = Process.Start(StartInfo("--self-host-primary-check"))!;
        if (!child.WaitForExit((int)Timeout.TotalMilliseconds))
        {
            child.Kill(entireProcessTree: true);
            throw new TimeoutException("SelfHost primary process did not exit");
        }
        if (child.ExitCode != 0) throw new InvalidDataException($"SelfHost primary process exit code {child.ExitCode}");
        return SelfHostType.GetConstructor(Type.EmptyTypes)!;
    }

    private static MethodInfo VerifyParentProcessMonitor()
    {
        var sentinelInfo = StartInfo("--parent-monitor-sentinel");
        sentinelInfo.RedirectStandardInput = true;
        using var sentinel = Process.Start(sentinelInfo)!;
        var watcherInfo = StartInfo("--parent-monitor-child");
        watcherInfo.ArgumentList.Add(sentinel.Id.ToString(CultureInfo.InvariantCulture));
        watcherInfo.RedirectStandardOutput = true;
        using var watcher = Process.Start(watcherInfo)!;
        try
        {
            if (watcher.StandardOutput.ReadLineAsync().WaitAsync(Timeout).GetAwaiter().GetResult() != "Monitoring" ||
                watcher.WaitForExit(1500) || sentinel.HasExited)
                throw new InvalidDataException("Parent monitor did not stay alive with its parent");
            sentinel.StandardInput.Close();
            if (!sentinel.WaitForExit(3000) || sentinel.ExitCode != 0 || !watcher.WaitForExit(5000) || watcher.ExitCode != -1)
                throw new InvalidDataException("Parent monitor did not terminate after its parent exited");
            return ParentMonitorMethod;
        }
        finally
        {
            if (!sentinel.HasExited) sentinel.Kill();
            if (!watcher.HasExited) watcher.Kill();
        }
    }

    private static void VerifyFacadeHelpers(List<object> records)
    {
        var common = typeof(IRequest).Assembly;
        var metadata = common.GetType("CefSharp.AssemblyInfo", true)!;
        object? Constant(Type owner, string name) => owner.GetField(name, Declared)!.GetRawConstantValue();
        void Mark(Type owner) => records.Add(new { type = owner.FullName });

        if (!Equals(Constant(metadata, "AssemblyVersion"), common.GetName().Version!.ToString(3)) ||
            !Equals(Constant(metadata, "AssemblyFileVersion"), common.GetCustomAttribute<AssemblyFileVersionAttribute>()!.Version) ||
            !Equals(Constant(metadata, "AssemblyCompany"), common.GetCustomAttribute<AssemblyCompanyAttribute>()!.Company) ||
            !Equals(Constant(metadata, "ComVisible"), common.GetCustomAttribute<ComVisibleAttribute>()!.Value))
            throw new InvalidDataException("CefSharp assembly metadata");
        Mark(metadata);

        var arguments = common.GetType("CefSharp.Internals.CefSharpArguments", true)!;
        if (!Equals(Constant(arguments, "SubProcessTypeArgument"), "--type") ||
            !Equals(Constant(arguments, "HostProcessIdArgument"), "--host-process-id") ||
            !Equals(Constant(arguments, "ExitIfParentProcessClosed"), "--cefsharpexitsub"))
            throw new InvalidDataException("CefSharp subprocess switches");
        Mark(arguments);

        var initializer = typeof(Request).Assembly.GetType("CefSharp.Initializer", true)!;
        string? cefPath = (string?)initializer.GetProperty("LibCefPath", Declared)!.GetValue(null);
        if (cefPath == null || !File.Exists(cefPath) ||
            !string.Equals(Path.GetFullPath(cefPath), Path.Combine(AppContext.BaseDirectory, "libcef.dll"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("CefSharp initializer native library path");
        Mark(initializer);

        var decorator = common.GetType("CefSharp.Internals.CookieManagerDecorator", true)!;
        var constructor = decorator.GetConstructor(Declared, null, [typeof(ICookieManager), typeof(TaskCompletionCallback)], null)!;
        using var context = new RequestContext();
        using var managerReady = new TaskCompletionCallback();
        using var manager = context.GetCookieManager(managerReady);
        if (!managerReady.Task.WaitAsync(Timeout).GetAwaiter().GetResult())
            throw new InvalidDataException("Cookie manager initialization");
        using (var pending = new TaskCompletionCallback())
        using (var other = context.GetCookieManager(null))
        using (var blocked = (ICookieManager)constructor.Invoke([other, pending]))
        {
            try
            {
                blocked.FlushStore(null);
                throw new InvalidDataException("Uninitialized cookie decorator accepted a flush");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("not initialized", StringComparison.OrdinalIgnoreCase)) { }
        }
        using var ready = (ICookieManager)constructor.Invoke([manager, managerReady]);
        const string origin = "https://cookie.fixture.invalid/";
        if (!ready.SetCookieAsync(origin, new Cookie { Name = "cleanup", Value = "fixture", Path = "/" }).WaitAsync(Timeout).GetAwaiter().GetResult() ||
            ready.VisitUrlCookiesAsync(origin, false).WaitAsync(Timeout).GetAwaiter().GetResult().Single(c => c.Name == "cleanup").Value != "fixture" ||
            ready.DeleteCookiesAsync(origin, "cleanup").WaitAsync(Timeout).GetAwaiter().GetResult() != 1)
            throw new InvalidDataException("Initialized cookie decorator did not forward operations");
        ready.Dispose();
        if (!manager.IsDisposed) throw new InvalidDataException("Cookie decorator did not release its cookie manager");
        Mark(decorator);
    }

    internal static MethodInfo VerifyFinalizer(Type owner, Func<object> create)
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
            throw new InvalidDataException($"Unexpected finalization state for {owner.FullName}: disposed={explicitRelease.Short.IsAlive}/{explicitRelease.Long.IsAlive}, implicit={implicitRelease.Short.IsAlive}/{implicitRelease.Long.IsAlive}");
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
