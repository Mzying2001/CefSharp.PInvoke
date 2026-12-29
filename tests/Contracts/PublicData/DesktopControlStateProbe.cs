#if LIVE_PROTOCOL
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using CefSharp;
using CefSharp.Enums;
using CefSharp.Internals;
using CefSharp.OffScreen;

internal static class DesktopControlStateProbe
{
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const string StartPage = "data:text/html,<title>Initial fixture</title><main>initial</main>";
    private const string NextPage = "data:text/html,<title>Next fixture</title><main>next</main>";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr parent, IntPtr window);

    private sealed class FixtureTouch(int id) : TouchDevice(id)
    {
        internal System.Windows.Point Position;
        internal TouchAction Action;

        public override TouchPoint GetTouchPoint(IInputElement relativeTo) =>
            new(this, Position, new System.Windows.Rect(Position, new System.Windows.Size(1, 1)), Action);

        public override TouchPointCollection GetIntermediateTouchPoints(IInputElement relativeTo) =>
            new() { GetTouchPoint(relativeTo) };
    }

    internal static void Run(string output, bool stylus = false)
    {
        ExceptionDispatchInfo? failed = null;
        var thread = new Thread(() =>
        {
            try { RunSta(output, stylus); }
            catch (Exception e) { failed = ExceptionDispatchInfo.Capture(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failed?.Throw();
    }

    private static void RunSta(string output, bool stylus)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        var records = new List<object>();
        try
        {
            if (stylus)
            {
                StylusProbe.Observe(records);
                File.WriteAllText(output, JsonSerializer.Serialize(records));
                return;
            }
            foreach (string kind in new[] { "Wpf", "Wpf.HwndHost", "WinForms", "OffScreen" }) Observe(kind, records);
            ObserveWpfCreation(records);
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void ObserveWpfCreation(List<object> records)
    {
        const string library = "CefSharp.Wpf";
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll"));
        var owner = assembly.GetType(library + ".ChromiumWebBrowser", true)!;
        var touch = assembly.GetType(library + ".Experimental.ChromiumWebBrowserWithTouchSupport", true)!;
        var explicitParent = owner.GetConstructor([typeof(HwndSource), typeof(string), typeof(System.Windows.Size)])!;
        var touchConstructor = touch.GetConstructor(Type.EmptyTypes)!;

        using var source = new HwndSource(new HwndSourceParameters("CefSharp browser constructor fixture")
        {
            Width = 280, Height = 160, PositionX = -5000, PositionY = -5000
        });
        var size = new System.Windows.Size(280, 160);
        int explicitBrowser = Observe(explicitParent, [source, StartPage, size], false);
        int touchBrowser = Observe(touchConstructor, [], true);
        if (explicitBrowser == touchBrowser) throw new InvalidDataException("Independent WPF browser constructors");

        int Observe(ConstructorInfo constructor, object[] parameters, bool attach)
        {
            var view = (FrameworkElement)constructor.Invoke(parameters);
            using var lifetime = (IDisposable)view;
            var browser = (IWebBrowser)view;
            try
            {
                if (attach)
                {
                    owner.GetProperty("Address")!.SetValue(view, StartPage);
                    source.RootVisual = view;
                }
                Wait(() => browser.IsBrowserInitialized && browser.CanExecuteJavascriptInMainFrame && !browser.IsLoading);
                var page = browser.EvaluateScriptAsync("document.querySelector('main').textContent");
                Wait(() => page.IsCompleted);
                var result = page.GetAwaiter().GetResult();
                int id = browser.GetBrowser().Identifier;
                if (!result.Success || !Equals(result.Result, "initial") || id <= 0)
                    throw new InvalidDataException("WPF constructor navigation");
                records.Add(new { type = constructor.DeclaringType!.FullName, constructor.Name, id = $"{library}/0x{constructor.MetadataToken:x8}" });
                return id;
            }
            finally { if (attach) source.RootVisual = null; }
        }

        static void Wait(Func<bool> complete)
        {
            var watch = Stopwatch.StartNew();
            while (!complete())
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("WPF constructor browser");
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Thread.Sleep(5);
            }
        }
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
                Record(owner.GetMethod("OnAddressChanged", Declared, null, [typeof(string), typeof(string)], null)!);
                Record(owner.GetProperty("Title")!.SetMethod!);
                var initialZoom = chromium.GetZoomLevelAsync();
                Until(() => initialZoom.IsCompleted, "initial native zoom");
                Expect(Get("ZoomLevel"), initialZoom.GetAwaiter().GetResult());
                Record(owner.GetMethod("OnIsBrowserInitializedChanged", Declared, null, [typeof(bool), typeof(bool)], null)!);
                Set("ZoomLevel", typeof(double), 1d);
                var nativeZoom = chromium.GetZoomLevelAsync();
                Until(() => nativeZoom.IsCompleted, "native zoom");
                Expect(nativeZoom.GetAwaiter().GetResult(), 1d);
                Record(owner.GetMethod("OnZoomLevelChanged", Declared, null, [typeof(double), typeof(double)], null)!);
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
                IntPtr childHandle = IntPtr.Zero;
                if (kind == "Wpf")
                {
                    var template = ((System.Windows.Controls.Control)view).Template;
                    var image = (System.Windows.Controls.Image)template.FindName("PART_image", visual);
                    Until(() => image.Source is System.Windows.Media.Imaging.BitmapSource, "WPF template paint");
                    Record(owner.GetMethod("OnApplyTemplate", Declared)!);
                    Record(owner.GetMethod("CreateBrowser", Declared, null, [typeof(HwndSource), typeof(System.Windows.Size)], null)!);
                    Record(owner.GetMethod("CreateOffscreenBrowser", Declared)!);

                    var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var paint = owner.GetEvent("Paint")!;
                    EventHandler verifyPixel = (sender, args) =>
                    {
                        var payload = args.GetType();
                        if (sender != view || payload.GetProperty("IsPopup")!.GetValue(args) is true) return;
                        var dirty = (CefSharp.Structs.Rect)payload.GetProperty("DirtyRect")!.GetValue(args)!;
                        int width = (int)payload.GetProperty("Width")!.GetValue(args)!;
                        int height = (int)payload.GetProperty("Height")!.GetValue(args)!;
                        var buffer = (IntPtr)payload.GetProperty("Buffer")!.GetValue(args)!;
                        if (dirty.Width <= 0 || dirty.Height <= 0 || width <= 1 || height <= 1 || buffer == IntPtr.Zero) return;
                        int offset = checked(((height / 2) * width + width / 2) * sizeof(int));
                        if (Marshal.ReadInt32(buffer, offset) == unchecked((int)0xff112233)) painted.TrySetResult();
                    };
                    var paintListener = Delegate.CreateDelegate(paint.EventHandlerType!, verifyPixel.Target, verifyPixel.Method);
                    paint.AddEventHandler(view, paintListener);
                    try
                    {
                        var restyle = chromium.EvaluateScriptAsync("document.documentElement.style.backgroundColor = 'rgb(17, 34, 51)'; true;");
                        Until(() => restyle.IsCompleted, "WPF paint fixture style");
                        Expect(restyle.GetAwaiter().GetResult().Result, true);
                        Until(() => painted.Task.IsCompleted, "WPF browser paint pixel");
                    }
                    finally { paint.RemoveEventHandler(view, paintListener); }
                    Record(owner.GetMethod("OnPaint", Declared, null,
                        [typeof(bool), typeof(CefSharp.Structs.Rect), typeof(IntPtr), typeof(int), typeof(int)], null)!);

                    var timer = (DispatcherTimer)owner.GetField("tooltipTimer", Declared)!.GetValue(view)!;
                    var tooltip = (System.Windows.Controls.ToolTip)owner.GetField("toolTip", Declared)!.GetValue(view)!;
                    ((IWebBrowserInternal)view).SetTooltipText("WPF fixture tooltip");
                    Until(() => timer.IsEnabled, "WPF tooltip callback timer");
                    Expect(owner.GetProperty("TooltipText")!.GetValue(view), "WPF fixture tooltip");
                    Until(() => tooltip.IsOpen, "WPF tooltip open");
                    Expect(((System.Windows.Controls.TextBlock)tooltip.Content).Text, "WPF fixture tooltip");
                    ((IWebBrowserInternal)view).SetTooltipText(string.Empty);
                    Until(() => !timer.IsEnabled && !tooltip.IsOpen, "WPF tooltip reset");
                    Expect(owner.GetProperty("TooltipText")!.GetValue(view), string.Empty);
                    Record(owner.GetMethod("OnTooltipTextChanged", Declared, null, [typeof(string), typeof(string)], null)!);
                    Record(owner.GetMethod("OpenOrCloseToolTip", Declared)!);

                    var keyboard = owner.GetEvent("VirtualKeyboardRequested")!;
                    int browserId = chromium.GetBrowser().Identifier;
                    int delivered = 0;
                    EventHandler observe = (_, args) =>
                    {
                        var data = args.GetType();
                        if (data.GetProperty("Browser")!.GetValue(args) is IBrowser browser && browser.Identifier == browserId &&
                            Equals(data.GetProperty("TextInputMode")!.GetValue(args), TextInputMode.Text))
                            Interlocked.Increment(ref delivered);
                    };
                    var listener = Delegate.CreateDelegate(keyboard.EventHandlerType!, observe.Target, observe.Method);
                    void RequestKeyboard()
                    {
                        var simulate = Cef.UIThreadTaskFactory.StartNew(() =>
                            ((IRenderWebBrowser)view).OnVirtualKeyboardRequested(chromium.GetBrowser(), TextInputMode.Text));
                        Until(() => simulate.IsCompleted, "virtual keyboard callback");
                        simulate.GetAwaiter().GetResult();
                    }
                    keyboard.AddEventHandler(view, listener);
                    try
                    {
                        RequestKeyboard();
                        Expect(Volatile.Read(ref delivered), 1);
                    }
                    finally { keyboard.RemoveEventHandler(view, listener); }
                    RequestKeyboard();
                    Expect(Volatile.Read(ref delivered), 1);
                    Record(owner.GetMethod("OnVirtualKeyboardRequested", Declared)!);
                    Record(keyboard.AddMethod!);
                    Record(keyboard.RemoveMethod!);
                    Record(keyboard);

                    string? BrowserVisibility()
                    {
                        var get = chromium.EvaluateScriptAsync("document.visibilityState");
                        Until(() => get.IsCompleted, "page visibility");
                        var reply = get.GetAwaiter().GetResult();
                        if (!reply.Success) throw new InvalidDataException(reply.Message);
                        return reply.Result as string;
                    }
                    visual.Visibility = Visibility.Collapsed;
                    Until(() => BrowserVisibility() == "hidden", "hidden WPF browser");
                    visual.Visibility = Visibility.Visible;
                    Until(() => BrowserVisibility() == "visible", "visible WPF browser");
                    Record(owner.GetMethod("OnBrowserWasHidden", Declared)!);

                    owner.GetProperty("ZoomLevel")!.SetValue(view, 0d);
                    var unscaled = chromium.GetZoomLevelAsync();
                    Until(() => unscaled.IsCompleted, "touch fixture zoom reset");
                    Expect(unscaled.GetAwaiter().GetResult(), 0d);
                    var installTouch = chromium.EvaluateScriptAsync("""
                        window.inputFixture = [];
                        for (const name of ['touchstart', 'touchmove', 'touchend']) {
                            document.addEventListener(name, event => {
                                const point = event.changedTouches[0];
                                inputFixture.push(name + ':' + point.clientX + ',' + point.clientY);
                            });
                        }
                        true;
                        """);
                    Until(() => installTouch.IsCompleted, "touch fixture setup");
                    Expect(installTouch.GetAwaiter().GetResult().Result, true);
                    using var tools = chromium.GetBrowser().GetDevToolsClient();
                    var touchSupport = tools.Emulation.SetTouchEmulationEnabledAsync(true, 1);
                    Until(() => touchSupport.IsCompleted, "touch emulation setup");
                    Expect(touchSupport.GetAwaiter().GetResult().Success, true);
                    FixtureTouch touch = new(17);
                    foreach (var (name, routed, action, x, y) in new[]
                    {
                        ("OnTouchDown", UIElement.TouchDownEvent, TouchAction.Down, 30, 40),
                        ("OnTouchMove", UIElement.TouchMoveEvent, TouchAction.Move, 60, 75),
                        ("OnTouchUp", UIElement.TouchUpEvent, TouchAction.Up, 60, 75)
                    })
                    {
                        touch.Position = new System.Windows.Point(x, y);
                        touch.Action = action;
                        var input = new TouchEventArgs(touch, Environment.TickCount) { RoutedEvent = routed };
                        visual.RaiseEvent(input);
                        Expect(input.Handled, true);
                        Record(owner.GetMethod(name, Declared)!);
                    }
                    object? touchEvents = null;
                    try
                    {
                        Until(() =>
                        {
                            var read = chromium.EvaluateScriptAsync("inputFixture.join('/')");
                            Until(() => read.IsCompleted, "touch page events");
                            touchEvents = read.GetAwaiter().GetResult().Result;
                            return Equals(touchEvents, "touchstart:30,40/touchmove:60,75/touchend:60,75");
                        }, "touch coordinate delivery");
                    }
                    catch (TimeoutException ex) { throw new InvalidDataException($"Touch events observed: {touchEvents}", ex); }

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
                else
                {
                    childHandle = ((HwndHost)view).Handle;
                    if (!IsWindow(childHandle) || !IsChild(parentHandle, childHandle))
                        throw new InvalidDataException("WPF native child window");
                    Record(owner.GetMethod("BuildWindowCore", Declared)!);
                    var scale = owner.GetField("dpiScale", Declared)!;
                    var original = (double)scale.GetValue(view)!;
                    var before = new DpiScale(original, original);
                    var after = new DpiScale(1.5, 1.5);
                    Call("OnDpiChanged", [typeof(DpiScale), typeof(DpiScale)], before, after);
                    Expect(scale.GetValue(view), 1.5d);
                    Call("OnDpiChanged", [typeof(DpiScale), typeof(DpiScale)], after, before);
                    Expect(scale.GetValue(view), original);
                }
                var first = new System.Windows.Controls.Border();
                var second = new System.Windows.Controls.Border();
                Set("CleanupElement", typeof(FrameworkElement), first);
                Set("CleanupElement", typeof(FrameworkElement), second);
                first.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                Expect(chromium.IsDisposed, false);
                second.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                Expect(chromium.IsDisposed, true);
                Record(owner.GetMethod("Dispose", Declared, null, [typeof(bool)], null)!);
                if (kind == "Wpf") Record(owner.GetMethod("Dispose", Declared, null, Type.EmptyTypes, null)!);
                else
                {
                    Until(() => !IsWindow(childHandle), "WPF native child window destruction");
                    Record(owner.GetMethod("DestroyWindowCore", Declared)!);
                }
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
