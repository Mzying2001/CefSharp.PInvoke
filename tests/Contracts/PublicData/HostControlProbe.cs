#if LIVE_PROTOCOL
using CefSharp;
using System.Linq.Expressions;
using System.Reflection;
using System.Windows.Threading;

internal static class HostControlProbe
{
    public static void Verify(List<object> records)
    {
        var library = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.WinForms.dll"));
        Type Load(string name) => library.GetType("CefSharp.WinForms." + name, true)!;
        const BindingFlags local = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        const BindingFlags statics = BindingFlags.Public | BindingFlags.Static;
        var type = Load("Host.ChromiumHostControl");
        var baseType = type.BaseType!;
        void Record(MemberInfo m) => records.Add(new { type = m.DeclaringType!.FullName, m.Name, id = $"CefSharp.WinForms/0x{m.MetadataToken:x8}" });
        object? Invoke(MethodBase member, object? instance, params object?[] args)
        {
            var result = member is ConstructorInfo ctor ? ctor.Invoke(args) : member.Invoke(instance, args);
            Record(member);
            return result;
        }
        object? Call(Type owner, object instance, string name, params object?[] args) =>
            Invoke(owner.GetMethods(local).Single(m => m.Name == name && m.GetParameters().Length == args.Length), instance, args);
        void Check(object? actual, object? expected)
        {
            if (!Equals(actual, expected)) throw new InvalidDataException($"Expected {expected}, observed {actual}");
        }
        void Wait(Func<bool> ready)
        {
            var until = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                if (until.Elapsed.TotalSeconds > 10) throw new TimeoutException("Control state");
                Application.DoEvents();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Thread.Sleep(5);
            }
        }
        const string first = "data:text/html,<title>first</title>one";
        const string second = "data:text/html,<title>second</title><script>console.log('host fixture')</script>two";
        var offscreen = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.OffScreen.dll"))
            .GetType("CefSharp.OffScreen.ChromiumWebBrowser", true)!;
        var offCtor = offscreen.GetConstructors().Single(c => c.GetParameters()[0].ParameterType == typeof(string));
        using var off = (IDisposable)offCtor.Invoke([first, null, null, true, null, true]);
        var initial = (Task)offscreen.GetMethod("WaitForInitialLoadAsync")!.Invoke(off, null)!;
        Wait(() => initial.IsCompleted);
        initial.GetAwaiter().GetResult();
        var browser = (IBrowser)offscreen.GetMethod("GetBrowser")!.Invoke(off, null)!;

        using var form = new Form { Left = -5000, Top = -5000, StartPosition = FormStartPosition.Manual,
            Width = 500, Height = 320, ShowInTaskbar = false };
        using var host = (Control)Invoke(type.GetConstructor(Type.EmptyTypes)!, null)!;
        Record(baseType.GetConstructor(local, null, Type.EmptyTypes, null)!);
        using var child = new Panel();
        host.Controls.Add(child);
        form.Controls.Add(host);
        form.Show();
        Check(Call(baseType, host, "get_DefaultSize"), new Size(200, 100));
        Check(Call(baseType, host, "IsInputKey", Keys.Tab), true);
        Check(Call(baseType, host, "IsInputKey", Keys.Shift | Keys.Right), true);
        Call(baseType, host, "set_BrowserHwnd", child.Handle);
        Check(Call(baseType, host, "get_BrowserHwnd"), child.Handle);
        Call(baseType, host, "set_IsActivating", true);
        Check(Call(baseType, host, "get_IsActivating"), true);
        Call(baseType, host, "set_IsActivating", false);
        Check(Call(baseType, host, "get_IsActivating"), false);
        Call(baseType, host, "ResizeBrowser", 170, 80);
        Check(child.Size, new Size(170, 80));
        Call(baseType, host, "OnSizeChanged", EventArgs.Empty);
        Check(child.Size, host.Size);
        host.Hide();
        Call(baseType, host, "OnVisibleChanged", EventArgs.Empty);
        Check(child.Size, Size.Empty);
        host.Show();
        Call(baseType, host, "OnVisibleChanged", EventArgs.Empty);
        Check(child.Size, host.Size);

        var interceptorType = Load("Internals.ParentFormMessageInterceptor");
        var interceptor = (NativeWindow)Invoke(interceptorType.GetConstructors().Single(), null, host)!;
        try
        {
            Call(interceptorType, interceptor, "RefindParentForm");
            Check(interceptor.Handle, form.Handle);
            int moving = 0;
            EventHandler<EventArgs> moved = (_, _) => moving++;
            Call(interceptorType, interceptor, "add_Moving", moved);
            Call(interceptorType, interceptor, "OnMoving");
            Check(moving, 1);
            Call(interceptorType, interceptor, "remove_Moving", moved);
            Call(interceptorType, interceptor, "OnMoving");
            Check(moving, 1);
        }
        finally { Call(interceptorType, interceptor, "Dispose"); }
        Check(interceptor.Handle, IntPtr.Zero);

        var initialized = baseType.GetEvent("IsBrowserInitializedChanged")!;
        int notifications = 0;
        EventHandler state = (_, _) => notifications++;
        Invoke(initialized.AddMethod!, host, state);
        baseType.GetMethod("RaiseIsBrowserInitializedChangedEvent", local)!.Invoke(host, null);
        Check(notifications, 1);
        Invoke(initialized.RemoveMethod!, host, state);
        baseType.GetMethod("RaiseIsBrowserInitializedChangedEvent", local)!.Invoke(host, null);
        Check(notifications, 1);
        Record(initialized);

        var binding = type.GetProperty("BrowserCore")!;
        Check(Call(type, host, "get_IsBrowserInitialized"), false);
        binding.SetValue(host, browser);
        try
        {
            Check(Call(type, host, "get_BrowserCore"), browser);
            Check(Call(type, host, "get_IsBrowserInitialized"), true);
            Check(Invoke(type.GetMethod("FromBrowser", statics)!, null, browser), null);
            Check(Invoke(baseType.GetMethod("FromBrowser", statics)!.MakeGenericMethod(type), null, browser), null);
            using var frame = (IFrame)Call(type, host, "GetMainFrame")!;
            if (!frame.IsMain || !frame.Url.Contains("first")) throw new InvalidDataException("Frame");

            var events = new Dictionary<string, int>();
            var remove = new List<(EventInfo Event, Delegate Target, EventInfo Source, Delegate Relay)>();
            foreach (var evt in type.GetEvents(local))
            {
                var entry = evt.Name == "LoadingStateChanged" ? "OnLoadingStateChange" : "On" + evt.Name;
                var callback = type.GetMethod(entry, local)!;
                var source = offscreen.GetEvent(evt.Name)!;
                Action<object> relay = args => callback.Invoke(host, [args]);
                var signature = evt.EventHandlerType!;
                var parameters = signature.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
                var feed = Expression.Lambda(signature, Expression.Invoke(Expression.Constant(relay),
                    Expression.Convert(parameters[1], typeof(object))), parameters).Compile();
                Action seen = () =>
                {
                    lock (events) events[evt.Name] = events.GetValueOrDefault(evt.Name) + 1;
                };
                var capture = Expression.Lambda(signature, Expression.Invoke(Expression.Constant(seen)), parameters).Compile();
                Invoke(evt.AddMethod!, host, capture);
                source.AddEventHandler(off, feed);
                remove.Add((evt, capture, source, feed));
            }
            bool Has(string name)
            {
                lock (events) return events.ContainsKey(name);
            }

            var waiting = (Task)Call(type, host, "WaitForNavigationAsync", TimeSpan.FromSeconds(10), CancellationToken.None)!;
            Call(type, host, "LoadUrl", second);
            Wait(() => waiting.IsCompleted && Has("ConsoleMessage") && Has("TitleChanged"));
            waiting.GetAwaiter().GetResult();
            Check(Call(type, host, "get_CanGoBack"), true);
            Check(Call(type, host, "get_CanGoForward"), false);
            var back = (Task)Call(type, host, "LoadUrlAsync", first)!;
            Wait(() => back.IsCompleted);
            back.GetAwaiter().GetResult();
            Wait(() => CallWithoutRecord("get_IsLoading") is false && ((string)CallWithoutRecord("get_Address")!).Contains("first"));
            Check(Call(type, host, "get_IsLoading"), false);
            if (!((string)Call(type, host, "get_Address")!).Contains("first")) throw new InvalidDataException("Address");
            var missing = new Uri(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".html")).AbsoluteUri;
            Call(type, host, "LoadUrl", missing);
            Wait(() => Has("LoadError"));
            foreach (var (evt, target, source, relay) in remove)
            {
                source.RemoveEventHandler(off, relay);
                Invoke(evt.RemoveMethod!, host, target);
                if (!Has(evt.Name)) throw new InvalidDataException(evt.Name);
                Record(evt);
            }
        }
        finally { binding.SetValue(host, null); }
        Call(type, host, "Dispose", true);
        Record(baseType.GetMethod("Dispose", local)!);
        Check(Call(baseType, host, "get_BrowserHwnd"), IntPtr.Zero);
        object? CallWithoutRecord(string name) => type.GetMethod(name, local)!.Invoke(host, null);
    }
}
#endif
