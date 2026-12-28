#if LIVE_PROTOCOL
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CefSharp;
using CefSharp.OffScreen;

internal static class DesktopControlStateProbe
{
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const string StartPage = "data:text/html,<title>Initial fixture</title><main>initial</main>";
    private const string NextPage = "data:text/html,<title>Next fixture</title><main>next</main>";

    internal static void Run(string output)
    {
        ExceptionDispatchInfo? failed = null;
        var thread = new Thread(() =>
        {
            try { RunSta(output); }
            catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failed?.Throw();
    }

    private static void RunSta(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        var records = new List<object>();
        try
        {
            foreach (string kind in new[] { "Wpf", "Wpf.HwndHost", "WinForms", "OffScreen" }) Observe(kind, records);
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void Observe(string kind, List<object> records)
    {
        string library = "CefSharp." + kind.Split('.')[0];
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll"));
        Type owner = assembly.GetType("CefSharp." + kind + ".ChromiumWebBrowser", true)!;
        void Record(MemberInfo member) => records.Add(new
        {
            type = owner.FullName, member.Name, id = $"{library}/0x{member.MetadataToken:x8}"
        });
        void Expect(object? value, object? expected)
        {
            if (!Equals(value, expected)) throw new InvalidDataException($"{kind}: expected {expected}, observed {value}");
        }
        void Until(Func<bool> ready, string purpose)
        {
            var watch = Stopwatch.StartNew();
            while (!ready())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(kind + " " + purpose);
                System.Windows.Forms.Application.DoEvents();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Thread.Sleep(5);
            }
        }
        using var browserSettings = new BrowserSettings(false) { DefaultFontSize = 20 };
        using var context = new RequestContext();
        bool wpf = kind.StartsWith("Wpf", StringComparison.Ordinal);
        bool offscreen = kind == "OffScreen";
        var ctor = owner.GetConstructors().Single(c => c.GetParameters().FirstOrDefault()?.ParameterType == typeof(string));
        object view = ctor.Invoke(kind switch
        {
            "WinForms" => [StartPage, context],
            "OffScreen" => [StartPage, browserSettings, context, false, null, true],
            _ => [StartPage]
        });
        using var lifetime = (IDisposable)view;
        var chromium = (IWebBrowser)view;
        Record(ctor);
        object? Call(string name, Type[] signature, params object?[] args)
        {
            var method = owner.GetMethod(name, Declared, null, signature, null) ?? throw new MissingMethodException(owner.FullName, name);
            var value = method.Invoke(method.IsStatic ? null : view, args);
            Record(method);
            return value;
        }
        object? Get(string name) => Call("get_" + name, []);
        void Set(string name, Type type, object value) => Call("set_" + name, [type], value);
        object Field(string name)
        {
            var field = owner.GetField(name, Declared)!;
            Record(field);
            return field.GetValue(null)!;
        }
        if (!offscreen)
        {
            Set("BrowserSettings", typeof(IBrowserSettings), browserSettings);
            Expect(Get("BrowserSettings"), browserSettings);
            Set("RequestContext", typeof(IRequestContext), context);
            Expect(Get("RequestContext"), context);
        }
        using var form = kind == "WinForms" ? new Form { Left = -5000, Top = -5000, StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = false, ClientSize = new System.Drawing.Size(321, 213) } : null;
        var window = wpf ? new Window { Left = -5000, Top = -5000, ShowInTaskbar = false, ShowActivated = false,
            Width = 500, Height = 340, Content = view } : null;
        try
        {
            if (window != null) window.Show();
            if (form != null)
            {
                ((Control)view).Dock = DockStyle.Fill;
                form.Controls.Add((Control)view);
                form.Show();
            }
            if (offscreen) Call("CreateBrowser", [typeof(IWindowInfo), typeof(IBrowserSettings)], null, browserSettings);
            Until(() => chromium.IsBrowserInitialized && chromium.CanExecuteJavascriptInMainFrame, "initial context");
            var page = chromium.EvaluateScriptAsync("document.querySelector('main').textContent");
            Until(() => page.IsCompleted, "initial document");
            var result = page.GetAwaiter().GetResult();
            if (!result.Success) throw new InvalidDataException(result.Message);
            Expect(result.Result, "initial");
            Expect(browserSettings.DefaultFontSize, 20);
            using var actual = chromium.GetBrowser().GetHost().RequestContext;
            Expect(actual.IsSame(context), true);

            if (wpf)
            {
                var visual = (FrameworkElement)view;
                Set("Address", typeof(string), NextPage);
                Until(() => Equals(owner.GetProperty("Title")!.GetValue(view), "Next fixture") && !chromium.IsLoading, "native title");
                Record(owner.GetProperty("Title")!.SetMethod!);
                foreach (string name in new[] { "CanGoBack", "CanGoForward", "Address", "IsLoading", "Title", "ZoomLevel",
                             "ZoomLevelIncrement", "CleanupElement", "TooltipText", "WebBrowser" })
                {
                    var property = (DependencyProperty)Field(name + "Property");
                    Expect(property.OwnerType, owner);
                    Expect(visual.GetValue(property), Get(name));
                }
                if (kind == "Wpf") Expect(visual.GetValue((DependencyProperty)Field("IsBrowserInitializedProperty")), true);
                Set("WebBrowser", typeof(IWebBrowser), chromium);
                Expect(Get("WebBrowser"), chromium);
                var parentHandle = new WindowInteropHelper(window!).Handle;
                string factory = kind == "Wpf" ? "CreateOffscreenBrowserWindowInfo" : "CreateBrowserWindowInfo";
                using var windowInfo = (IWindowInfo)Call(factory, [typeof(IntPtr)], parentHandle)!;
                Expect(windowInfo.ParentWindowHandle, parentHandle);
                Expect(windowInfo.WindowlessRenderingEnabled, kind == "Wpf");
                if (kind == "Wpf")
                {
                    var initialScale = (float)Get("DpiScaleFactor")!;
                    var initial = new DpiScale(initialScale, initialScale);
                    var alternate = new DpiScale(1.5, 1.5);
                    Call("OnDpiChanged", [typeof(DpiScale), typeof(DpiScale)], initial, alternate);
                    Expect(Get("DpiScaleFactor"), 1.5f);
                    var screen = (CefSharp.Structs.ScreenInfo)Call("GetScreenInfo", [])!;
                    Expect(screen.DeviceScaleFactor, 1.5f);
                    var viewRect = (CefSharp.Structs.Rect)Call("GetViewRect", [])!;
                    if (viewRect.Width <= 0 || viewRect.Height <= 0) throw new InvalidDataException("WPF view rect");
                    var location = (System.Windows.Point)Call("GetBrowserScreenLocation", [])!;
                    Expect(location, visual.PointToScreen(new System.Windows.Point()));
                    var byRef = typeof(int).MakeByRefType();
                    object?[] coords = [10, 20, 0, 0];
                    Call("GetScreenPoint", [typeof(int), typeof(int), byRef, byRef], coords);
                    Expect(coords[2], (int)(location.X + 15));
                    Expect(coords[3], (int)(location.Y + 30));
                    Call("OnDpiChanged", [typeof(DpiScale), typeof(DpiScale)], alternate, initial);
                    Expect(Get("DpiScaleFactor"), initialScale);
                    Record(owner.GetProperty("DpiScaleFactor", Declared)!.SetMethod!);
                    Record(owner.GetMethod("NotifyDpiChange", Declared)!);
                    var idle = (Task)Call("WaitForRenderIdleAsync", [typeof(int), typeof(TimeSpan?), typeof(CancellationToken)],
                        50, TimeSpan.FromSeconds(5), CancellationToken.None)!;
                    Until(() => idle.IsCompleted, "render idle");
                    idle.GetAwaiter().GetResult();
                }
                var first = new System.Windows.Controls.Border();
                var second = new System.Windows.Controls.Border();
                Set("CleanupElement", typeof(FrameworkElement), first);
                Set("CleanupElement", typeof(FrameworkElement), second);
                first.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                Expect(chromium.IsDisposed, false);
                second.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                Expect(chromium.IsDisposed, true);
                Record(owner.GetMethod("OnCleanupElementChanged", Declared, [typeof(FrameworkElement), typeof(FrameworkElement)])!);
            }
            else if (form != null)
            {
                var native = (Control)view;
                using var windowInfo = (IWindowInfo)Call("CreateBrowserWindowInfo", [typeof(IntPtr)], native.Handle)!;
                Expect(windowInfo.WindowlessRenderingEnabled, false);
                Expect(windowInfo.ParentWindowHandle, native.Handle);
                Expect(Call("FromBrowser", [typeof(IBrowser)], chromium.GetBrowser()), native);
            }
            else
            {
                // A null render handler selects the OffScreen control's own geometry paths.
                Set("RenderHandler", typeof(IRenderHandler), null!);
                Set("DeviceScaleFactor", typeof(float), 1.25f);
                Set("Size", typeof(System.Drawing.Size), new System.Drawing.Size(321, 213));
                Expect(Get("DeviceScaleFactor"), 1.25f);
                var screen = (CefSharp.Structs.ScreenInfo)Call("GetScreenInfo", [])!;
                Expect(screen.DeviceScaleFactor, 1.25f);
                var rectangle = (CefSharp.Structs.Rect)Call("GetViewRect", [])!;
                Expect(rectangle, new CefSharp.Structs.Rect(0, 0, 321, 213));
                object?[] coords = [10, 20, -1, -1];
                var byRef = typeof(int).MakeByRefType();
                Expect(Call("GetScreenPoint", [typeof(int), typeof(int), byRef, byRef], coords), false);
                Expect(coords[2], 0);
                Expect(coords[3], 0);
            }
        }
        finally { window?.Close(); }
    }
}
#endif
