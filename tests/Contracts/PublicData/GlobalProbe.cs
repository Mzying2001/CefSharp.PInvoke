using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;

internal static class GlobalProbe
{
    private sealed class Counter : IDisposable
    {
        public int Count;
        public void Dispose() => Count++;
    }

    public static void Run(string layer, string mode, string output)
    {
        var thread = new Thread(() => RunSta(layer, mode, output));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    private static void RunSta(string layer, string mode, string output)
    {
        try { Verify(layer, mode, output); }
        catch (Exception ex)
        {
            File.WriteAllText(output + ".error", ex.ToString());
            Environment.ExitCode = 1;
        }
    }

    private static void Verify(string layer, string mode, string output)
    {
        Load("CefSharp", "CefSharp.CefSharpSettings").GetProperty("ShutdownOnExit")!.SetValue(null, false);
        bool runtime = layer == "runtime";
        Type Load(string library, string name) =>
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll")).GetType(name, true)!;
        var cef = runtime ? Load("CefSharp.Core.Runtime", "CefSharp.Core.Cef") : Load("CefSharp.Core", "CefSharp.Cef");
        var settings = runtime ? Load("CefSharp.Core.Runtime", "CefSharp.Core.CefSettingsBase")
            : Load("CefSharp.OffScreen", "CefSharp.OffScreen.CefSettings");
        var rows = new List<object>();
        object? Call(string name, params object?[] args)
        {
            var method = cef.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == name && m.GetParameters().Length == args.Length &&
                    (args.Length != 3 || name != "Initialize" ||
                    m.GetParameters()[2].ParameterType.Name == (mode == "app" ? "IApp" : "IBrowserProcessHandler")));
            var value = method.Invoke(null, args);
            rows.Add(new
            {
                type = cef.FullName, name, mode, parameters = method.GetParameters().Select(p => p.ParameterType.Name),
                result = value is string or bool or int or uint or Enum ? value.ToString() : null
            });
            return value;
        }
        void Check(string name, object expected, params object?[] args)
        {
            var value = Call(name, args);
            if (!Equals(value, expected)) throw new InvalidDataException($"{name}: {value} vs {expected}");
        }

        using var config = (IDisposable)Activator.CreateInstance(settings)!;
        settings.GetProperty("RootCachePath")!.SetValue(config, Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")));
        bool pump = mode is "external" or "loop";
        if (pump)
        {
            var switches = (IDictionary<string, string>)settings.GetProperty("CefCommandLineArgs")!.GetValue(config)!;
            WindowsTestBrowserSettings.Apply(switches);
            switches["disable-background-networking"] = "";
            switches["disable-gpu"] = "";
            switches["disable-extensions"] = "";
            string helper = Path.Combine(AppContext.BaseDirectory, "CefSharp.BrowserSubprocess.exe");
            if (File.Exists(helper)) settings.GetProperty("BrowserSubprocessPath")!.SetValue(config, helper);
            Check("ExecuteProcess", -1);
            settings.GetProperty("MultiThreadedMessageLoop")!.SetValue(config, false);
            settings.GetProperty("ExternalMessagePump")!.SetValue(config, mode == "external");
        }
        if (!pump) Call("EnableWaitForBrowsersToClose");
        int shutdown = 0;
        EventHandler listener = (_, _) => shutdown++;
        if (!runtime) Call("add_ShutdownStarted", listener);
        if (mode == "async")
        {
            var task = (Task<bool>)Call("InitializeAsync", config, true, null)!;
            if (!task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult()) throw new InvalidDataException(mode);
        }
        else
        {
            object?[] inputs = mode switch
            {
                "default" => [config],
                "external" or "loop" => [config, true, DispatchProxy.Create(
                    Load("CefSharp", "CefSharp.IBrowserProcessHandler"), typeof(ControlProbe.Handler))],
                "checked" => [config, true],
                "handler" or "app" => [config, true, null],
                _ => throw new ArgumentException(mode)
            };
            Check("Initialize", true, inputs);
        }

        try
        {
            Check("get_IsInitialized", true);
            Check("get_IsShutdown", false);
            if (pump)
            {
                if (!runtime)
                {
                    bool supported = (bool)Call("IsWindows10OrGreater")!;
                    try
                    {
                        Call("AssertIsWindows10OrGreater");
                        if (!supported) throw new InvalidDataException("Missing Windows manifest check");
                    }
                    catch (TargetInvocationException ex) when (!supported && ex.InnerException is ApplicationException error)
                    {
                        rows.Add(new { type = cef.FullName, name = "AssertIsWindows10OrGreater", mode,
                            parameters = Array.Empty<string>(), result = error.Message });
                    }
                }
                Call("SetCrashKeyValue", "fixture", "loop");
                var thread = Enum.Parse(Load("CefSharp", "CefSharp.CefThreadIds"), "TID_UI");
                int owner = Environment.CurrentManagedThreadId;
                bool dispatched = false;
                Action dispatch = () =>
                {
                    dispatched = Environment.CurrentManagedThreadId == owner &&
                        (bool)cef.GetMethod("CurrentlyOnThread")!.Invoke(null, [thread])!;
                    if (mode == "loop") Call("QuitMessageLoop");
                };
                Check("PostDelayedAction", true, thread, dispatch, 800);
                if (mode == "loop") Call("RunMessageLoop");
                else if (!runtime)
                {
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    var type = Load("CefSharp.Wpf", "CefSharp.Wpf.HwndHost.Handler.IntegratedMessageLoopBrowserProcessHandler");
                    var ctor = type.GetConstructor([typeof(Dispatcher), typeof(DispatcherPriority), typeof(int)])!;
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    var schedule = type.GetMethod("OnScheduleMessagePumpWork", flags)!;
                    var dispose = type.GetMethod("Dispose", flags)!;
                    var handler = (IDisposable)ctor.Invoke([dispatcher, DispatcherPriority.Render, 16]);
                    var timer = (DispatcherTimer)type.GetField("dispatcherTimer", flags)!.GetValue(handler)!;
                    try
                    {
                        if (!timer.IsEnabled || timer.Interval != TimeSpan.FromMilliseconds(16))
                            throw new InvalidDataException("Dispatcher timer setup");
                        Call("DoMessageLoopWork");
                        int posts = 0;
                        void Posted(object? sender, DispatcherHookEventArgs e)
                        {
                            if (e.Operation.Priority == DispatcherPriority.Render) posts++;
                        }
                        dispatcher.Hooks.OperationPosted += Posted;
                        try
                        {
                            schedule.Invoke(handler, [200L]);
                            if (posts != 0) throw new InvalidDataException("Delayed message pump");
                            schedule.Invoke(handler, [0L]);
                            if (posts != 1) throw new InvalidDataException("Immediate message pump");
                        }
                        finally { dispatcher.Hooks.OperationPosted -= Posted; }
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        while (!dispatched && watch.Elapsed < TimeSpan.FromSeconds(10))
                        {
                            dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                            Thread.Sleep(1);
                        }
                    }
                    finally { handler.Dispose(); }
                    schedule.Invoke(handler, [0L]);
                    if (timer.IsEnabled || type.GetField("dispatcher", flags)!.GetValue(handler) != null)
                        throw new InvalidDataException("Message pump disposal");
                    foreach (MethodBase member in new MethodBase[] { ctor, schedule, dispose })
                        rows.Add(new { type = type.FullName, name = member.Name, mode,
                            parameters = member.GetParameters().Select(p => p.ParameterType.Name) });
                }
                else
                {
                    var work = cef.GetMethod("DoMessageLoopWork")!;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    Call("DoMessageLoopWork");
                    while (!dispatched && watch.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        work.Invoke(null, null);
                        Thread.Sleep(1);
                    }
                }
                if (!dispatched) throw new InvalidDataException("Message loop dispatch");
            }
            if (mode == "default")
            {
                var version = (int)Call("get_ApiVersion")!;
                var hash = (string)Call("get_ApiHashPlatform")!;
                var commit = (string)Call("get_CefCommitHash")!;
                if (hash.Length != 40 || commit.Length == 0 || !((string)Call("get_CefVersion")!).EndsWith(
                    (string)Call("get_ChromiumVersion")!, StringComparison.Ordinal) ||
                    !Version.TryParse((string)Call("get_CefSharpVersion")!, out _)) throw new InvalidDataException("Versions");
                Check("ApiHash", hash, version, 0);
                Check("ApiHash", commit, version, 2);
                if (!runtime) Check("ApiHash", hash, version);
                Check("ColorSetARGB", 0xff0a0b0cu, 255u, 10u, 11u, 12u);
                Check("GetMimeType", "text/html", ".html");
                Check("GetMimeType", "application/octet-stream", "unknownext");
                Check("MapChromeCommandNameToId", -1, "");
                var parts = Call("ParseUrl", "https://EXAMPLE.org:8443/path?q=1")!;
                if (!Equals(parts.GetType().GetProperty("Host")!.GetValue(parts), "example.org") ||
                    Call("ParseUrl", "invalid") != null) throw new InvalidDataException("ParseUrl");
                Call(runtime ? "IsWindows10OrGreaterEx" : "IsWindows10OrGreater");
                Call("get_CrashReportingEnabled");
                Call("GetMinLogLevel");
                Call("GetExitCode");
                using var context = (IDisposable?)Call("GetGlobalRequestContext") ?? throw new InvalidDataException("Context");
                using var cookies = (IDisposable?)Call("GetGlobalCookieManager", (object?)null) ?? throw new InvalidDataException("Cookies");
                if (runtime) ((IDisposable)Call("GetGlobalCookieManager")!).Dispose();
                object[] entry = ["https://example.invalid", "https", "target.invalid", false];
                Check("AddCrossOriginWhitelistEntry", true, entry);
                Check("RemoveCrossOriginWhitelistEntry", true, entry);
                Check("ClearCrossOriginWhitelist", true);
                Check("ClearSchemeHandlerFactories", true);
                var browserType = Load("CefSharp.OffScreen", "CefSharp.OffScreen.ChromiumWebBrowser");
                var ctor = browserType.GetConstructors().Single(c => c.GetParameters()[0].ParameterType == typeof(string));
                using var browser = (IDisposable)ctor.Invoke(["about:blank", null, null, true, null, true]);
                var load = (Task)browserType.GetMethod("WaitForInitialLoadAsync")!.Invoke(browser, null)!;
                load.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
                var threadType = Load("CefSharp", "CefSharp.CefThreadIds");
                foreach (var (property, id) in new[] { ("UI", "TID_UI"), ("IO", "TID_IO"), ("File", "TID_FILE_BACKGROUND") })
                {
                    var factory = (TaskFactory)Call("get_" + property + "ThreadTaskFactory")!;
                    if (runtime)
                    {
                        var alternate = new TaskFactory(factory.Scheduler!);
                        try
                        {
                            Call("set_" + property + "ThreadTaskFactory", alternate);
                            Check("get_" + property + "ThreadTaskFactory", alternate);
                        }
                        finally { Call("set_" + property + "ThreadTaskFactory", factory); }
                        Check("get_" + property + "ThreadTaskFactory", factory);
                    }
                    var thread = Enum.Parse(threadType, id);
                    var timeout = TimeSpan.FromSeconds(15);
                    var current = cef.GetMethod("CurrentlyOnThread")!;
                    var check = System.Linq.Expressions.Expression.Lambda<Func<bool>>(
                        System.Linq.Expressions.Expression.Call(current, System.Linq.Expressions.Expression.Constant(thread))).Compile();
                    if (!factory.StartNew(check).WaitAsync(timeout).GetAwaiter().GetResult()) throw new InvalidDataException(id);
                    Check("CurrentlyOnThread", false, thread);
                    foreach (bool delayed in new[] { false, true })
                    {
                        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        Action action = () => done.TrySetResult(check());
                        if (delayed) Check("PostDelayedAction", true, thread, action, 50);
                        else Check("PostAction", true, thread, action);
                        if (!done.Task.WaitAsync(timeout).GetAwaiter().GetResult() || delayed && watch.ElapsedMilliseconds < 30)
                            throw new InvalidDataException(id);
                    }
                }
                var retained = new Counter();
                var removed = new Counter();
                Call("AddDisposable", retained);
                Call("AddDisposable", removed);
                Call("RemoveDisposable", removed);
                Call("PreShutdown");
                if (retained.Count != 1 || removed.Count != 0) throw new InvalidDataException("Registered disposables");
                Call("RemoveDisposable", retained);
            }
        }
        finally
        {
            if (mode == "default") Call("WaitForBrowsersToClose");
            else if (!pump) Call("WaitForBrowsersToClose", 500);
            // The official checked shutdown pumps Chromium again after its loop has exited.
            Call(mode is "checked" or "loop" ? "ShutdownWithoutChecks" : "Shutdown");
        }
        Check("get_IsShutdown", true);
        if (!runtime)
        {
            Call("remove_ShutdownStarted", listener);
            if (shutdown != 1) throw new InvalidDataException($"Shutdown notifications: {shutdown}");
        }
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }
}
