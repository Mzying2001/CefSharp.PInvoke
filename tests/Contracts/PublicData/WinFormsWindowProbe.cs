#if LIVE_PROTOCOL
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using CefSharp;
using CefSharp.Internals;
using CefSharp.OffScreen;
using CefSharp.Web;

internal static class WinFormsWindowProbe
{
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const int ProbeMessage = 0x8000 + 42;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr window, out WindowRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    internal static void Run(string output)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { RunSta(output); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private static void RunSta(string output)
    {
        CefSharpSettings.ShutdownOnExit = true;
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        Cef.EnableWaitForBrowsersToClose();
        Require(Cef.Initialize(settings), "CEF initialization");
        var records = new List<object>();
        try { Observe(records); }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void Observe(List<object> records)
    {
        const string library = "CefSharp.WinForms";
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll"));
        Type Type(string name) => assembly.GetType(library + "." + name, throwOnError: true)!;
        void Record(MemberInfo member) => records.Add(new
        {
            type = member.DeclaringType!.FullName, member.Name, id = $"{library}/0x{member.MetadataToken:x8}"
        });
        var viewType = Type("ChromiumWebBrowser");
        var constructor = viewType.GetConstructor([typeof(HtmlString), typeof(IRequestContext)])!;
        const string page = "<!doctype html><title>window probe</title><body style='margin:0'>" +
            "<section title='window tooltip' style='width:180px;height:70px'>fixture</section></body>";
        using var view = (Control)constructor.Invoke([(HtmlString)page, null]);
        var webBrowser = (IWebBrowser)view;
        var lifeSpanType = Type("Handler.LifeSpanHandler");
        webBrowser.LifeSpanHandler = (ILifeSpanHandler)lifeSpanType.GetConstructors().Single().Invoke([null]);
        using var form = new Form { Left = -5000, Top = -5000, StartPosition = FormStartPosition.Manual,
            Width = 600, Height = 400, ShowInTaskbar = false };
        using var panel = new Panel { Dock = DockStyle.Bottom, Height = 210 };
        int created = 0, destroyed = 0, disposed = 0;
        view.HandleCreated += (_, _) => created++;
        view.HandleDestroyed += (_, _) => destroyed++;
        view.Disposed += (_, _) => disposed++;
        view.Dock = DockStyle.Fill;
        form.Controls.Add(view);
        form.Controls.Add(panel);
        form.Show();
        Wait(() => webBrowser.IsBrowserInitialized && webBrowser.CanExecuteJavascriptInMainFrame, "WinForms browser initialized");
        var browser = webBrowser.GetBrowser();
        var host = browser.GetHost();
        var window = host.GetWindowHandle();
        Require(IsWindow(window) && IsChild(view.Handle, window), "CEF browser window");
        var title = Await(webBrowser.EvaluateScriptAsync("document.title"), "HtmlString navigation");
        Require(title.Success && Equals(title.Result, "window probe") && created == 1, "HtmlString and creation");
        var resize = viewType.GetMethod("ResizeBrowser", Declared)!;
        resize.Invoke(view, [195, 85]);
        Wait(() => GetClientRect(window, out var rect) && rect.Right - rect.Left == 195 && rect.Bottom - rect.Top == 85,
            "explicit native browser resize");
        var adapter = viewType.GetField("managedCefBrowserAdapter", Declared)!.GetValue(view)!;
        var runtimeResize = adapter.GetType().GetMethod("Resize", [typeof(int), typeof(int)])!;
        runtimeResize.Invoke(adapter, [view.Width, view.Height]);
        Wait(() => GetClientRect(window, out var rect) && rect.Right - rect.Left == view.Width && rect.Bottom - rect.Top == view.Height,
            "native browser resize restored");
        records.Add(new
        {
            type = runtimeResize.DeclaringType!.FullName, name = runtimeResize.Name,
            parameters = runtimeResize.GetParameters().Select(parameter => parameter.ParameterType.Name)
        });
        var tooltip = viewType.GetProperty("TooltipText")!.GetMethod!;
        var callbacks = (IWebBrowserInternal)view;
        callbacks.SetTooltipText("window tooltip");
        Require(Equals(tooltip.Invoke(view, null), "window tooltip"), "WinForms tooltip value");
        callbacks.SetTooltipText(string.Empty);
        Require(Equals(tooltip.Invoke(view, null), string.Empty), "WinForms tooltip reset");
        Record(constructor);
        Record(viewType.GetMethod("OnHandleCreated", Declared)!);
        Record(resize);
        Record(tooltip);

        var finder = Type("Experimental.ChromiumRenderWidgetHandleFinder");
        var byHandle = finder.GetMethod("TryFindHandle", [typeof(IntPtr), typeof(string), typeof(IntPtr).MakeByRefType()])!;
        var byView = finder.GetMethod("TryFindHandle", [typeof(IWebBrowser), typeof(IntPtr).MakeByRefType()])!;
        var byBrowser = finder.GetMethod("TryFindHandle", [typeof(IBrowser), typeof(IntPtr).MakeByRefType()])!;
        var className = (string)finder.GetField("ChromeRenderWidgetHostClassName")!.GetRawConstantValue()!;
        object?[] handleArgs = [window, className, null];
        Wait(() => byHandle.Invoke(null, handleArgs) is true, "renderer HWND");
        var renderer = (IntPtr)handleArgs[2]!;
        Require(IsWindow(renderer) && IsChild(window, renderer), "renderer child window");
        object?[] missingArgs = [window, "UnregisteredCefSharpFixture", renderer];
        Require(byHandle.Invoke(null, missingArgs) is false && Equals(missingArgs[2], IntPtr.Zero), "unknown window class");
        foreach (var (method, target) in new[] { (byView, (object)webBrowser), (byBrowser, browser) })
        {
            object?[] args = [target, null];
            Require(method.Invoke(null, args) is true && Equals(args[1], renderer), method.ToString()!);
            Record(method);
        }
        Record(byHandle);

        var widgetType = Type("Experimental.ChromiumWidgetNativeWindow");
        var widgetCtor = widgetType.GetConstructor([typeof(Control), typeof(IntPtr)])!;
        var onMessage = widgetType.GetMethod("OnWndProc", Declared)!;
        using (var child = new Panel())
        {
            panel.Controls.Add(child);
            var intercept = (NativeWindow)widgetCtor.Invoke([child, child.Handle]);
            try
            {
                int delivered = 0;
                Func<Message, bool> callback = message =>
                {
                    if (message.Msg != ProbeMessage) return false;
                    Require(message.HWnd == child.Handle && message.WParam == (IntPtr)17 && message.LParam == (IntPtr)23,
                        "native message parameters");
                    delivered++;
                    return true;
                };
                onMessage.Invoke(intercept, [callback]);
                SendMessageW(child.Handle, ProbeMessage, (IntPtr)17, (IntPtr)23);
                Require(delivered == 1, "native hook dispatch");
                onMessage.Invoke(intercept, [null]);
                SendMessageW(child.Handle, ProbeMessage, (IntPtr)17, (IntPtr)23);
                Require(delivered == 1, "native hook removal");
                onMessage.Invoke(intercept, [callback]);
                child.Dispose();
                Require(intercept.Handle == IntPtr.Zero, "native hook release on handle destruction");
            }
            finally { if (intercept.Handle != IntPtr.Zero) intercept.ReleaseHandle(); }
        }
        Record(widgetCtor);
        Record(onMessage);
        Record(widgetType.GetMethod("WndProc", Declared)!);

        VerifyParentWindowMessages(form, view, Type("Internals.ParentFormMessageInterceptor"), Record);
        VerifyBrowserFocus(form, panel, view, webBrowser, Record);

        var extensions = Type("WebBrowserExtensions");
        var destroy = extensions.GetMethod("DestroyWindow", [typeof(IChromiumWebBrowserBase)])!;
        try
        {
            destroy.Invoke(null, [view]);
            throw new InvalidDataException("DestroyWindow accepted a non-CEF thread");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
        using var empty = (Control)Activator.CreateInstance(Type("Host.ChromiumHostControl"))!;
        Require(!Await(Cef.UIThreadTaskFactory.StartNew(() => (bool)destroy.Invoke(null, [empty])!), "DestroyWindow without a browser"),
            "DestroyWindow without a browser");
        foreach (var show in extensions.GetMethods(Declared).Where(method => method.Name == "ShowDevToolsDocked"))
        {
            var parameter = show.GetParameters()[1].ParameterType;
            object parent = panel;
            Control? callbackControl = null;
            if (parameter != typeof(Control))
            {
                Action<Control> attach = control => { callbackControl = control; panel.Controls.Add(control); };
                var control = Expression.Parameter(parameter.GenericTypeArguments.Single());
                parent = Expression.Lambda(parameter, Expression.Invoke(Expression.Constant(attach), control), control).Compile();
            }
            const string name = "DockedDevTools";
            Require(show.Invoke(null, [view, null, name, DockStyle.Fill, 0, 0]) == null, "null DevTools parent");
            using var dock = (Control?)show.Invoke(null, [view, parent, name, DockStyle.Fill, 5, 5])
                ?? throw new InvalidDataException($"DevTools host control ({parameter}, browser disposed {view.IsDisposed})");
            Require(dock.Parent == panel && dock.Name == name && dock.Dock == DockStyle.Fill &&
                (parameter == typeof(Control) || callbackControl == dock), "DevTools parent attachment");
            var tools = (IChromiumWebBrowserBase)dock;
            Wait(() => tools.BrowserCore is { IsValid: true }, "docked DevTools browser");
            var toolsBrowser = tools.BrowserCore;
            var toolsWindow = Await(Cef.UIThreadTaskFactory.StartNew(() => toolsBrowser.GetHost().GetWindowHandle()),
                "DevTools browser handle");
            Require(toolsBrowser.Identifier != browser.Identifier && IsWindow(toolsWindow) && IsChild(dock.Handle, toolsWindow),
                $"docked native DevTools child (host {dock.Handle}, window {toolsWindow}, parent {GetParent(toolsWindow)})");
            Require(Await(Cef.UIThreadTaskFactory.StartNew(() => host.HasDevTools), "DevTools state"), "DevTools did not open");
            host.CloseDevTools();
            Wait(() => !IsWindow(toolsWindow), "DevTools child released");
            Require(IsWindow(window) && browser.IsValid, "DevTools shutdown affected the main window");
            Wait(() => !Await(Cef.UIThreadTaskFactory.StartNew(() => host.HasDevTools), "DevTools state"), "DevTools detached");
            Record(show);
        }
        Require(Await(Cef.UIThreadTaskFactory.StartNew(() => (bool)destroy.Invoke(null, [view])!), "DestroyWindow"),
            "DestroyWindow did not destroy the native browser window");
        Wait(() => !IsWindow(window), "WinForms browser HWND released");
        view.Dispose();
        Require(destroyed == 1 && disposed == 1 && !view.IsHandleCreated && webBrowser.IsDisposed, "WinForms view released");
        Record(viewType.GetMethod("OnHandleDestroyed", Declared)!);
        Record(viewType.GetMethod("Dispose", Declared, null, [typeof(bool)], null)!);
        Record(destroy);

        var unregister = viewType.GetMethod("UnregisterShutdownHandler", Declared)!;
        unregister.Invoke(null, null);
        form.Close();
        int exits = 0;
        EventHandler exited = (_, _) => exits++;
        EventHandler idle = (_, _) => Application.ExitThread();
        Application.ApplicationExit += exited;
        Application.Idle += idle;
        try { Application.Run(); }
        finally
        {
            Application.Idle -= idle;
            Application.ApplicationExit -= exited;
        }
        Require(exits == 1 && Cef.IsInitialized == true && !Cef.IsShutdown, "Explicit shutdown after WinForms exit");
        Record(unregister);
    }

    private static void VerifyParentWindowMessages(Form form, Control view, Type owner, Action<MemberInfo> record)
    {
        // The interceptor suppresses movement notifications at negative X coordinates.
        int previousLeft = form.Left;
        form.Left = Screen.AllScreens.Max(screen => screen.Bounds.Right) + 50;
        using var interceptor = (IDisposable)owner.GetConstructors().Single().Invoke([view]);
        var window = (NativeWindow)interceptor;
        Require(window.Handle == form.Handle, "parent form hook HWND");
        var moving = owner.GetEvent("Moving")!;
        var release = owner.GetMethod("Dispose", Declared, null, [typeof(bool)], null)!;
        const int Move = 0x0003;
        var location = (IntPtr)((form.Left + 13) & 0xffff | ((form.Top + 17) & 0xffff) << 16);
        int deliveries = 0;
        EventHandler<EventArgs> listener = (sender, args) =>
        {
            Require(ReferenceEquals(sender, view) && ReferenceEquals(args, EventArgs.Empty), "parent movement callback payload");
            deliveries++;
        };
        try
        {
            var onException = owner.GetMethod("OnThreadException", Declared)!;
            var error = new InvalidOperationException("interceptor fixture");
            int forwarded = 0;
            ThreadExceptionEventHandler receive = (_, args) =>
            {
                if (ReferenceEquals(args.Exception, error)) forwarded++;
            };
            Application.ThreadException += receive;
            try { onException.Invoke(interceptor, [error]); }
            finally { Application.ThreadException -= receive; }
            Require(forwarded == 0 && window.Handle == form.Handle, "Interceptor survives a thread exception without redispatch");
            record(onException);
            moving.AddEventHandler(interceptor, listener);
            SendMessageW(form.Handle, Move, IntPtr.Zero, location);
            Require(deliveries == 1, "parent movement callback");
            moving.RemoveEventHandler(interceptor, listener);
            SendMessageW(form.Handle, Move, IntPtr.Zero, location);
            Require(deliveries == 1, "parent movement unsubscription");

            moving.AddEventHandler(interceptor, listener);
            release.Invoke(interceptor, [true]);
            Require(window.Handle == IntPtr.Zero, "parent interceptor released HWND");
            SendMessageW(form.Handle, Move, IntPtr.Zero, location);
            Require(deliveries == 1, "parent movement after release");

            record(moving);
            record(owner.GetMethod("WndProc", Declared)!);
            record(release);
        }
        finally { form.Left = previousLeft; }
    }

    private static void VerifyBrowserFocus(Form form, Panel panel, Control view, IWebBrowser browser, Action<MemberInfo> record)
    {
        using var other = new TextBox();
        panel.Controls.Add(other);
        form.Activate();
        Require(other.Focus() && other.Focused && !view.Focused, "sibling received initial focus");
        var setup = Await(browser.EvaluateScriptAsync("window.fixtureFocus = []; " +
            "window.addEventListener('focus', () => fixtureFocus.push('focus')); " +
            "window.addEventListener('blur', () => fixtureFocus.push('blur')); document.hasFocus()"), "install focus listeners");
        Require(setup.Success && setup.Result is false, "page starts unfocused");
        int gotFocus = 0;
        EventHandler raised = (_, _) => gotFocus++;
        view.GotFocus += raised;
        try
        {
            view.Focus();
            Wait(() => view.Focused && Equals(Await(browser.EvaluateScriptAsync("document.hasFocus() && fixtureFocus.includes('focus')"),
                "page focus").Result, true), "WinForms browser focus");
            Require(gotFocus == 1, "managed focus callback");
            var focus = browser.FocusHandler;
            var handler = focus.GetType();
            var main = browser.GetBrowser();
            Require(handler.FullName == "CefSharp.WinForms.Internals.DefaultFocusHandler" &&
                focus.OnSetFocus(browser, main, CefFocusSource.FocusSourceNavigation) &&
                !focus.OnSetFocus(browser, main, CefFocusSource.FocusSourceSystem), "WinForms focus source");
            focus.OnGotFocus(browser, main);
            Require(view.Focused && form.ActiveControl == view, "WinForms focus activation");
            var initialFocus = view.GetType().GetMethod("OnSetBrowserInitialFocus", Declared)!;
            void ApplyInitialFocus()
            {
                Await(Cef.UIThreadTaskFactory.StartNew(() => initialFocus.Invoke(view, null)), "Request initial browser focus");
                Application.DoEvents();
            }
            ApplyInitialFocus();
            Require(view.Focused && gotFocus == 1, "Retain initial view focus");
            focus.OnTakeFocus(browser, main, true);
            Wait(() => other.Focused && !view.Focused && Equals(Await(browser.EvaluateScriptAsync("!document.hasFocus() && fixtureFocus.join(',') === 'focus,blur'"),
                "page blur").Result, true), "WinForms browser blur");
            ApplyInitialFocus();
            Require(other.Focused && Equals(Await(browser.EvaluateScriptAsync("document.hasFocus()"), "sibling focus").Result, false),
                "Initial browser focus does not steal sibling focus");
            record(initialFocus);
            record(handler.GetConstructor(Type.EmptyTypes)!);
            foreach (string name in new[] { "OnGotFocus", "OnSetFocus", "OnTakeFocus" })
                record(handler.GetMethod(name, Declared)!);
        }
        finally { view.GotFocus -= raised; }
        var owner = view.GetType();
        record(owner.GetMethod("OnGotFocus", Declared)!);
        var property = owner.GetProperty("Focused", Declared)!;
        record(property);
        record(property.GetMethod!);
    }

    private static T Await<T>(Task<T> task, string stage)
    {
        Wait(() => task.IsCompleted, stage);
        return task.GetAwaiter().GetResult();
    }

    private static void Wait(Func<bool> ready, string stage)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(stage);
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }

    private static void Require(bool valid, string stage)
    {
        if (!valid) throw new InvalidDataException(stage);
    }
}
#endif
