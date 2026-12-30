using System.Collections.Concurrent;
using System.Reflection;
using System.Linq.Expressions;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;

internal static class ViewProbe
{
    public static void Run(string kind, string output)
    {
        var thread = new Thread(() =>
        {
            try { Verify(kind, output); }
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

    private static void Verify(string kind, string output)
    {
        Type Load(string lib, string name) =>
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, lib + ".dll")).GetType(name, true)!;
        Load("CefSharp", "CefSharp.CefSharpSettings").GetProperty("ShutdownOnExit")!.SetValue(null, false);
        var cef = Load("CefSharp.Core", "CefSharp.Cef");
        var settings = Load("CefSharp.Wpf", "CefSharp.Wpf.CefSettings");
        using var config = (IDisposable)Activator.CreateInstance(settings)!;
        settings.GetProperty("RootCachePath")!.SetValue(config, Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")));
        WindowsTestBrowserSettings.Apply((IDictionary<string, string>)settings.GetProperty("CefCommandLineArgs")!.GetValue(config)!);
        cef.GetMethod("EnableWaitForBrowsersToClose")!.Invoke(null, null);
        var initialize = cef.GetMethods().Single(m => m.Name == "Initialize" && m.GetParameters().Length == 1);
        if (!Equals(initialize.Invoke(null, [config]), true)) throw new InvalidOperationException("CEF initialization");
        var records = new List<object>();
        try { Exercise(kind, records); }
        finally
        {
            try { cef.GetMethod("WaitForBrowsersToClose", [typeof(int)])!.Invoke(null, [10000]); }
            finally { cef.GetMethod("Shutdown", Type.EmptyTypes)!.Invoke(null, null); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void Exercise(string kind, List<object> records)
    {
        var library = "CefSharp." + kind.Split('.')[0];
        var type = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll"))
            .GetType("CefSharp." + kind + ".ChromiumWebBrowser", true)!;
        const string first = "data:text/html,<title>first</title>one";
        const string second = "data:text/html,<title>second</title><script>console.log('fixture');CefSharp.PostMessage('fixture')</script>two";
        var ctor = kind switch
        {
            "OffScreen" or "WinForms" => type.GetConstructors().Single(c => c.GetParameters().FirstOrDefault()?.ParameterType == typeof(string)),
            _ => type.GetConstructor([typeof(string)])!
        };
        using var view = (IDisposable)ctor.Invoke(kind switch
        {
            "OffScreen" => [first, null, null, false, null, true],
            "WinForms" => [first, null],
            _ => [first]
        });
        void Record(MemberInfo m) => records.Add(new { type = type.FullName, m.Name, id = $"{library}/0x{m.MetadataToken:x8}" });
        Record(ctor);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
        string last = "";
        object? Call(string name, params object?[] args)
        {
            last = name;
            var method = type.GetMethods(flags).Single(m => m.Name == name);
            var full = method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray();
            var result = method.Invoke(view, full);
            Array.Copy(full, args, args.Length);
            Record(method);
            return result;
        }
        object? Get(string name) => Call("get_" + name);
        void Check(string name, object expected)
        {
            var actual = Get(name);
            if (!Equals(actual, expected)) throw new InvalidDataException($"{kind}.{name} = {actual} instead of {expected}");
        }
        void Wait(Func<bool> ready, string name)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                if (timer.Elapsed.TotalSeconds > 12) throw new TimeoutException(kind + "." + name);
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Application.DoEvents();
                Thread.Sleep(10);
            }
        }
        void Await(Task task)
        {
            Wait(() => task.IsCompleted, last);
            task.GetAwaiter().GetResult();
        }
        Check("IsDisposed", false);
        foreach (var prop in type.GetProperties(flags))
        {
            if (prop.PropertyType == typeof(ICommand))
            {
                var command = (ICommand)Get(prop.Name)!;
                if (command == null || !ReferenceEquals(Get(prop.Name), command)) throw new InvalidDataException(prop.Name);
                _ = command.CanExecute(null);
            }
            if (prop.SetMethod?.IsPublic != true || prop.GetMethod?.IsPublic != true) continue;
            if (prop.Name is "ResizeHackEnabled" or "ResizeHackDelayInMs" or "ActivateBrowserOnCreation" or
                "UseParentFormMessageInterceptor" or "ParkControlOnHandleDestroyed" or "ZoomLevelIncrement")
            {
                var initial = Get(prop.Name)!;
                object other = initial is bool b ? !b : initial is int n ? (object)(n + 1) : (double)initial + 0.25;
                Call("set_" + prop.Name, other);
                Check(prop.Name, other);
                Call("set_" + prop.Name, initial);
                Check(prop.Name, initial);
            }
        }
        var seen = new ConcurrentDictionary<string, int>();
        var listeners = new Dictionary<EventInfo, Delegate>();
        foreach (var evt in type.GetEvents(flags))
        {
            Action observe = () => seen.AddOrUpdate(evt.Name, 1, (_, n) => n + 1);
            var signature = evt.EventHandlerType!;
            var parameters = signature.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType));
            var handler = Expression.Lambda(signature, Expression.Invoke(Expression.Constant(observe)), parameters).Compile();
            evt.AddEventHandler(view, handler);
            listeners.Add(evt, handler);
        }
        using var form = kind == "WinForms" ? new Form { Left = -5000, Top = -5000, StartPosition = FormStartPosition.Manual,
            Width = 500, Height = 320, ShowInTaskbar = false } : null;
        var window = kind.StartsWith("Wpf", StringComparison.Ordinal) ? new System.Windows.Window
        {
            Left = -5000, Top = -5000, Width = 500, Height = 320, ShowInTaskbar = false, ShowActivated = false, Content = view
        } : null;
        try
        {
            if (form != null)
            {
                ((Control)view).Dock = DockStyle.Fill;
                form.Controls.Add((Control)view);
                form.Show();
            }
            else if (window != null) window.Show();
            else Call("CreateBrowser");
            Await((Task)Call("WaitForInitialLoadAsync")!);
            Check("IsBrowserInitialized", true);
            Wait(() => Equals(type.GetProperty("IsLoading")!.GetValue(view), false), "Loading");
            Check("IsLoading", false);
            Check("CanGoForward", false);
            var browser = Get("BrowserCore")!;
            if (browser == null || Get("JavascriptObjectRepository") == null || Call("GetBrowser") == null)
                throw new InvalidDataException("Browser references");
            var id = browser.GetType().GetProperty("Identifier")!.GetValue(browser)!;
            object?[] lookup = [id, null];
            if (!Equals(Call("TryGetBrowserCoreById", lookup), true) || lookup[1] == null) throw new InvalidDataException("Browser lookup");
            Await((Task)Call("LoadUrlAsync", second)!);
            Wait(() => seen.ContainsKey("ConsoleMessage") && seen.ContainsKey("JavascriptMessageReceived"), "Message");
            Check("CanExecuteJavascriptInMainFrame", true);
            // The desktop address notification can be queued behind the script messages.
            Wait(() => type.GetProperty("Address")!.GetValue(view) is string url && url.Contains("second"), "Second address");
            if (!((string)Get("Address")!).Contains("second")) throw new InvalidDataException("Address");
            Await((Task)Call("GetContentSizeAsync")!);
            var navigation = (Task)Call("WaitForNavigationAsync")!;
            Call("LoadUrl", first);
            Await(navigation);
            Check("CanGoBack", true);
            Call("Load", second);
            Wait(() => seen["ConsoleMessage"] >= 2, "Reload");
            Wait(() => seen["JavascriptMessageReceived"] >= 2 && Equals(type.GetProperty("IsLoading")!.GetValue(view), false), "Loaded");
            foreach (var name in new[] { "FrameLoadStart", "FrameLoadEnd", "LoadingStateChanged", "TitleChanged" })
                if (!seen.ContainsKey(name)) throw new InvalidDataException(name);
            if (type.GetMethod("CaptureScreenshotAsync", flags) is MethodInfo capture)
            {
                var parameter = capture.GetParameters()[0].ParameterType;
                var format = Enum.Parse(Nullable.GetUnderlyingType(parameter) ?? parameter, "Png", true);
                var task = (Task<byte[]>)Call("CaptureScreenshotAsync", format)!;
                Await(task);
                using var png = new MemoryStream(task.Result);
                using var decoded = new Bitmap(png);
                if (decoded.Width < 10 || decoded.Height < 10) throw new InvalidDataException("Capture dimensions");
            }
            if (kind.StartsWith("Wpf", StringComparison.Ordinal))
            {
                Check("Title", "second");
                var increment = (double)Get("ZoomLevel")!;
                Call("set_ZoomLevel", increment + 0.5);
                Check("ZoomLevel", increment + 0.5);
                Call("set_ZoomLevel", increment);
                Check("ZoomLevel", increment);
            }
            if (kind == "OffScreen")
            {
                var resize = (Task)Call("ResizeAsync", 320, 200, 1f)!;
                Await(resize);
                Check("Size", new Size(320, 200));
                var bitmapTask = (Task)Call("ScreenshotAsync", false)!;
                Await(bitmapTask);
                using var bitmap = (Bitmap)bitmapTask.GetType().GetProperty("Result")!.GetValue(bitmapTask)!;
                using var snapshot = (Bitmap)Call("ScreenshotOrNull")!;
                if (bitmap.Width != 320 || bitmap.Height != 200 || snapshot.Size != bitmap.Size)
                    throw new InvalidDataException("Resize");
            }
            string missing = new Uri(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".html")).AbsoluteUri;
            Call("LoadUrl", missing);
            Wait(() => seen.ContainsKey("LoadError"), "LoadError");
            foreach (var (evt, handler) in listeners)
            {
                evt.RemoveEventHandler(view, handler);
                if (seen.ContainsKey(evt.Name)) Record(evt);
            }
        }
        finally
        {
            window?.Close();
            form?.Close();
            view.Dispose();
        }
        Check("IsDisposed", true);
    }
}
