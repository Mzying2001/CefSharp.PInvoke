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
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

internal static class WpfKeyboardProbe
{
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmCreateContext();

    [DllImport("imm32.dll")]
    private static extern bool ImmDestroyContext(IntPtr context);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetCandidateWindow(IntPtr context, int index, out CandidateForm form);

    [StructLayout(LayoutKind.Sequential)]
    private struct CandidateForm
    {
        internal int Index, Style, X, Y, Left, Top, Right, Bottom;
    }

    public class PaintReceiver : DispatchProxy
    {
        internal object?[]? Received;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != "OnAcceleratedPaint" || Received != null)
                throw new InvalidDataException(targetMethod?.Name);
            Received = args;
            return null;
        }
    }

    public class MouseTransform : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != "TransformMousePoint") throw new InvalidDataException(targetMethod?.Name);
            args![0] = new System.Windows.Point(34, 46);
            return null;
        }
    }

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
        var dispatcher = Dispatcher.CurrentDispatcher;
        CefSharpSettings.ShutdownOnExit = true;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        var records = new List<object>();
        try
        {
            Observe(records);
            dispatcher.InvokeShutdown();
            if (!dispatcher.HasShutdownFinished || Cef.IsInitialized != true || Cef.IsShutdown)
                throw new InvalidDataException("Dispatcher shutdown still owns CEF");
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static void Observe(List<object> records)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.Wpf.dll"));
        Type Wpf(string name) => assembly.GetType("CefSharp.Wpf." + name, true)!;
        void Record(MemberInfo method) => records.Add(new
        {
            type = method.DeclaringType!.FullName, method.Name, id = $"CefSharp.Wpf/0x{method.MetadataToken:x8}"
        });
        object? Call(object target, string name, Type[] signature, params object?[] args)
        {
            var owner = target as Type ?? target.GetType();
            MethodBase method = name == ".ctor" ? owner.GetConstructor(Declared & ~BindingFlags.Static, null, signature, null)! :
                owner.GetMethod(name, Declared, null, signature, null) ?? throw new MissingMethodException(owner.FullName, name);
            var result = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target is Type ? null : target, args);
            Record(method);
            return result;
        }
        void Require(bool condition, string action)
        {
            if (!condition) throw new InvalidDataException(action);
        }
        void Until(Func<bool> done, string action)
        {
            var started = Stopwatch.StartNew();
            while (!done())
            {
                if (started.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(action);
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                Thread.Sleep(5);
            }
        }
        Type owner = Wpf("ChromiumWebBrowser");
        var browser = (IWebBrowser)Activator.CreateInstance(owner, ["data:text/html,<input id='editor' autofocus>"])!;
        using var lifetime = (IDisposable)browser;
        var visual = (FrameworkElement)browser;
        var window = new Window { Left = -5000, Top = -5000, Width = 420, Height = 240, ShowInTaskbar = false, Content = visual };
        try
        {
            window.Show();
            Until(() => browser.IsBrowserInitialized && browser.CanExecuteJavascriptInMainFrame, "WPF keyboard browser");
            var source = (HwndSource)PresentationSource.FromVisual(visual)!;
            var handler = owner.GetProperty("WpfKeyboardHandler")!;
            var original = (IDisposable)handler.GetValue(browser)!;
            original.Dispose();
            Call(browser, "SetupWpfKeyboardHandler", []);
            Require(handler.GetValue(browser) != null, "System keyboard handler");
            ((IDisposable)handler.GetValue(browser)!).Dispose();
            var modernType = Wpf("Internals.WpfKeyboardHandler");
            var modern = Call(modernType, ".ctor", [owner], browser)!;
            var owningBrowser = modernType.GetField("owner", Declared)!;
            Require(ReferenceEquals(owningBrowser.GetValue(modern), browser), "WPF keyboard owner");
            Record(owningBrowser);
            handler.SetValue(browser, modern);
            Call(modern, "Setup", [typeof(HwndSource)], source);
            var hostFocus = Cef.UIThreadTaskFactory.StartNew(() => browser.GetBrowser().GetHost().SetFocus(true));
            Until(() => hostFocus.IsCompleted, "CEF keyboard focus");
            hostFocus.GetAwaiter().GetResult();
            window.Activate();
            visual.Focus();

            object? Script(string js)
            {
                var task = browser.EvaluateScriptAsync(js);
                Until(() => task.IsCompleted, "keyboard page script");
                var response = task.GetAwaiter().GetResult();
                if (!response.Success) throw new InvalidDataException(response.Message);
                return response.Result;
            }
            Script("editor.focus(); window.keys=[]; editor.onkeyup=e=>keys.push(e.key); true;");
            var down = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.End) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            var up = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.End) { RoutedEvent = Keyboard.PreviewKeyUpEvent };
            Call(browser, "OnPreviewKeyDown", [typeof(KeyEventArgs)], down);
            Call(browser, "OnPreviewKeyUp", [typeof(KeyEventArgs)], up);
            Require(down.Handled && up.Handled, "WPF preview navigation keys");
            Record(modernType.GetMethod("HandleKeyPress", Declared)!);
            Until(() => Equals(Script("keys.includes('End')"), true), "CEF navigation key");
            TextCompositionEventArgs Compose(string text) =>
                new(Keyboard.PrimaryDevice, new TextComposition(InputManager.Current, visual, text))
                { RoutedEvent = TextCompositionManager.PreviewTextInputEvent };
            var text = Compose("Qa");
            Call(browser, "OnPreviewTextInput", [typeof(TextCompositionEventArgs)], text);
            Require(text.Handled, "WPF modern text handled");
            Record(modernType.GetMethod("HandleTextInput", Declared)!);
            Until(() => Equals(Script("editor.value"), "Qa"), "CEF modern text");

            Call(browser, "UseLegacyKeyboardHandler", []);
            Record(modernType.GetMethod("Dispose", Declared)!);
            var legacy = handler.GetValue(browser)!;
            var legacyType = Wpf("Internals.WpfLegacyKeyboardHandler");
            Require(legacy.GetType() == legacyType, "Legacy keyboard selected");
            Record(legacyType.GetConstructor([owner])!);
            Record(legacyType.GetMethod("Setup", Declared)!);
            var ignored = Compose("ignored");
            Call(legacy, "HandleTextInput", [typeof(TextCompositionEventArgs)], ignored);
            Require(!ignored.Handled && Equals(Script("editor.value"), "Qa"), "Legacy managed text deferral");
            var navigation = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.End) { RoutedEvent = Keyboard.PreviewKeyUpEvent };
            Call(legacy, "HandleKeyPress", [typeof(KeyEventArgs)], navigation);
            Require(navigation.Handled, "Legacy navigation key");

            Type[] nativeSignature = [typeof(IntPtr), typeof(int), typeof(IntPtr), typeof(IntPtr), typeof(bool).MakeByRefType()];
            object?[] native = [source.Handle, 0x0102, new IntPtr('z'), IntPtr.Zero, false];
            Require(visual.IsKeyboardFocused, "WPF window keyboard focus");
            Require(Equals(Call(legacy, "SourceHook", nativeSignature, native), IntPtr.Zero) && native[4] is true, "Legacy WM_CHAR");
            Until(() => Equals(Script("editor.value"), "Qaz"), "CEF legacy text");
            Call(legacy, "Dispose", []);
            Require(legacyType.GetField("source", Declared)!.GetValue(legacy) == null, "Legacy hook detached");

            var imeType = Wpf("Experimental.WpfImeKeyboardHandler");
            var ime = Call(imeType, ".ctor", [owner], browser)!;
            foreach (int locale in new[] { 0x0404, 0x0804, 0x0411, 0x0412, 0x0409 })
                Require(Equals(Call(imeType, "UseImeKeyboardHandler", [typeof(int)], locale), locale != 0x0409), "IME language selection");
            Call(ime, "Setup", [typeof(HwndSource)], source);
            Call(ime, "Setup", [typeof(HwndSource)], source);
            var installed = imeType.GetField("isSetup", Declared)!;
            Require(installed.GetValue(ime) is true, "IME hook installed");
            Require(imeType.GetField("isActive", Declared)!.GetValue(ime) is true, "IME active on focused control");
            Call(ime, "ChangeCompositionRange", [typeof(CefSharp.Structs.Range), typeof(CefSharp.Structs.Rect[])],
                new CefSharp.Structs.Range(1, 2), new[] { new CefSharp.Structs.Rect(2, 3, 4, 5) });
            var transformed = imeType.GetField("compositionBounds", Declared)!;
            double scale = ((IRenderWebBrowser)browser).GetScreenInfo()?.DeviceScaleFactor ?? 1;
            var position = visual.TransformToAncestor(window).Transform(new System.Windows.Point());
            var expected = new CefSharp.Structs.Rect((int)((position.X + 2) * scale), (int)((position.Y + 3) * scale),
                (int)(4 * scale), (int)(5 * scale));
            Until(() => transformed.GetValue(ime) is IList<CefSharp.Structs.Rect> { Count: 1 } bounds &&
                bounds[0].Equals(expected), "IME composition bounds");
            handler.SetValue(browser, ime);
            Call(browser, "OnImeCompositionRangeChanged", [typeof(CefSharp.Structs.Range), typeof(CefSharp.Structs.Rect[])],
                new CefSharp.Structs.Range(0, 1), new[] { new CefSharp.Structs.Rect(10, 11, 12, 13) });
            Until(() => transformed.GetValue(ime) is IList<CefSharp.Structs.Rect> { Count: 1 } next &&
                next[0].X == (int)((position.X + 10) * scale) && next[0].Width == (int)(12 * scale), "Forwarded IME range");
            Call(ime, "Dispose", []);
            Require(installed.GetValue(ime) is false, "IME hook detached");

            var popup = (FrameworkElement)owner.GetField("popupImage", Declared)!.GetValue(browser)!;
            Call(browser, "OnPopupSize", [typeof(CefSharp.Structs.Rect)], new CefSharp.Structs.Rect(10, 15, 70, 45));
            Call(browser, "OnPopupShow", [typeof(bool)], true);
            Until(() => popup.Visibility == Visibility.Visible && popup.Width == 70 && popup.Height == 45 &&
                System.Windows.Controls.Canvas.GetLeft(popup) == 10 && System.Windows.Controls.Canvas.GetTop(popup) == 15,
                "Popup bounds and visibility");
            Call(browser, "OnPopupShow", [typeof(bool)], false);
            Until(() => popup.Visibility == Visibility.Hidden, "Hide popup");

            var nativeHost = browser.GetBrowser().GetHost();
            Script("document.body.style.cssText='margin:0; height:180px; cursor:crosshair'; editor.style.display='none'; true");
            var previousCursor = visual.Cursor;
            nativeHost.SendMouseMoveEvent(new MouseEvent(30, 40, CefEventFlags.None), false);
            Until(() => visual.Cursor != null && visual.Cursor != previousCursor, "WPF page cursor");
            Record(owner.GetMethod("OnCursorChange", Declared)!);

            var menuType = Wpf("Handler.ContextMenuHandler");
            browser.MenuHandler = (IContextMenuHandler)Call(menuType, ".ctor", [typeof(bool)], true)!;
            Script("document.body.innerHTML = '<a href=https://fixture.invalid/menu style=display:block;height:140px>Menu</a>'; true");
            System.Windows.Controls.ContextMenu? capturedMenu = null;
            var menuProperty = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(FrameworkElement.ContextMenuProperty, owner)!;
            EventHandler changed = (_, _) => capturedMenu ??= visual.ContextMenu;
            menuProperty.AddValueChanged(visual, changed);
            var click = Cef.UIThreadTaskFactory.StartNew(() =>
            {
                var point = new MouseEvent(30, 40, CefEventFlags.None);
                nativeHost.SendMouseClickEvent(point, MouseButtonType.Right, false, 1);
                nativeHost.SendMouseClickEvent(point, MouseButtonType.Right, true, 1);
            });
            Until(() => click.IsCompleted, "Context click");
            click.GetAwaiter().GetResult();
            try { Until(() => capturedMenu != null, "WPF context menu opened"); }
            finally { menuProperty.RemoveValueChanged(visual, changed); }
            var menu = capturedMenu!;
            var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
            Require(items.Any(i => Equals(i.Header, "Show DevTools (Inspect)")) &&
                items.Any(i => Equals(i.Header, "Close DevTools")), "DevTools menu items");
            Record(menuType.GetMethod("OnBeforeContextMenu", Declared)!);
            Record(menuType.GetMethod("RunContextMenu", Declared)!);
            menu.IsOpen = false;
            Until(() => visual.ContextMenu == null, "WPF context menu dismissed");
            Record(menuType.GetMethod("OnContextMenuDismissed", Declared)!);
            Require(Equals(Script("getSelection().removeAllRanges(); getSelection().toString()"), ""), "Empty page selection");
            var model = Wpf("Handler.ContextMenuExecuteModel");
            var select = Activator.CreateInstance(model, CefMenuCommand.SelectAll, new List<string>(), 30, 40, "", "")!;
            Call(browser.MenuHandler, "ExecuteCommand", [typeof(IBrowser), model], browser.GetBrowser(), select);
            Until(() => Equals(Script("getSelection().toString().trim()"), "Menu"), "Context command selected page text");

            Script("""
                document.body.textContent = 'mouse';
                window.inputs = [];
                for (const name of ['mousemove', 'wheel', 'mousedown', 'mouseup', 'mouseout'])
                    document.addEventListener(name, e => inputs.push([name,e.clientX,e.clientY,e.deltaY]), true);
                true
                """);
            var transform = owner.GetProperty("MousePositionTransform", Declared)!;
            var originalTransform = transform.GetValue(browser);
            transform.SetValue(browser, DispatchProxy.Create(transform.PropertyType, typeof(MouseTransform)));
            try
            {
                var device = Mouse.PrimaryDevice;
                Call(browser, "OnMouseMove", [typeof(MouseEventArgs)], new MouseEventArgs(device, 1) { RoutedEvent = Mouse.MouseMoveEvent, Source = visual });
                Until(() => Equals(Script("inputs.some(([n,x,y])=>n==='mousemove' && x===34 && y===46)"), true), "Mouse move");
                var wheel = new MouseWheelEventArgs(device, 2, -120) { RoutedEvent = Mouse.MouseWheelEvent, Source = visual };
                Call(browser, "OnMouseWheel", [typeof(MouseWheelEventArgs)], wheel);
                Require(wheel.Handled, "Wheel consumed");
                Until(() => Equals(Script("inputs.some(([n,x,y,d])=>n==='wheel' && x===34 && y===46 && d>0)"), true), "Wheel delivery");

                // WPF reads the physical button state. Check managed focus and inject the press through CEF.
                Keyboard.ClearFocus();
                var mouseDown = new MouseButtonEventArgs(device, 3, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent, Source = visual };
                Call(browser, "OnMouseDown", [typeof(MouseButtonEventArgs)], mouseDown);
                Require(mouseDown.Handled && visual.IsKeyboardFocused, "Mouse focus");
                Require(visual.CaptureMouse(), "Capture mouse");
                Script("inputs.length=0; true");
                nativeHost.SendMouseClickEvent(new MouseEvent(34, 46, CefEventFlags.LeftMouseButton), MouseButtonType.Left, false, 1);
                Until(() => Equals(Script("inputs.some(([n])=>n==='mousedown')"), true), "CEF press");
                bool lost = false;
                visual.LostMouseCapture += (_, _) => lost = true;
                var mouseUp = new MouseButtonEventArgs(device, 4, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent, Source = visual };
                Call(browser, "OnMouseUp", [typeof(MouseButtonEventArgs)], mouseUp);
                Require(mouseUp.Handled && lost && !visual.IsMouseCaptured, "Release capture");
                Record(owner.GetMethod("OnLostMouseCapture", Declared)!);
                Until(() => Equals(Script("inputs.some(([n,x,y])=>n==='mouseup' && x===34 && y===46)"), true), "Mouse release");
                var tooltip = owner.GetProperty("TooltipText", Declared)!;
                ((IWebBrowserInternal)browser).SetTooltipText("fixture");
                Until(() => Equals(tooltip.GetValue(browser), "fixture"), "Tooltip set");
                Call(browser, "OnMouseLeave", [typeof(MouseEventArgs)], new MouseEventArgs(device, 5) { RoutedEvent = Mouse.MouseLeaveEvent, Source = visual });
                Until(() => string.IsNullOrEmpty((string?)tooltip.GetValue(browser)), "Mouse leave clears tooltip");
            }
            finally
            {
                visual.ReleaseMouseCapture();
                transform.SetValue(browser, originalTransform);
            }

            var nativeApi = Wpf("Internals.ImeNative");
            var formType = nativeApi.GetNestedType("CANDIDATEFORM")!;
            var form = Activator.CreateInstance(formType)!;
            formType.GetField("dwStyle")!.SetValue(form, 0x40); // CFS_CANDIDATEPOS
            var positionField = formType.GetField("ptCurrentPos")!;
            var point = positionField.GetValue(form)!;
            var coordinates = positionField.FieldType.GetFields();
            coordinates[0].SetValue(point, 34);
            coordinates[1].SetValue(point, 46);
            positionField.SetValue(form, point);
            var context = ImmCreateContext();
            Require(context != IntPtr.Zero, "Private IME context");
            try
            {
                Require(Equals(Call(nativeApi, "ImmSetCandidateWindow", [typeof(IntPtr), formType.MakeByRefType()], context, form), 1) &&
                    ImmGetCandidateWindow(context, 0, out var actual) && actual.Style == 0x40 && actual.X == 34 && actual.Y == 46,
                    "IME candidate position");
            }
            finally { Require(ImmDestroyContext(context), "Release private IME context"); }

            var imeNative = Wpf("Internals.ImeHandler");
            var byRef = typeof(string).MakeByRefType();
            object?[] result = [IntPtr.Zero, 0U, null];
            Require(Equals(Call(imeNative, "GetResult", [typeof(IntPtr), typeof(uint), byRef], result), false) &&
                string.IsNullOrEmpty((string?)result[2]), "No active IME result");
            var lines = new List<CefSharp.Structs.CompositionUnderline>();
            object?[] composition = [IntPtr.Zero, 0U, lines, 0, null];
            Require(Equals(Call(imeNative, "GetComposition", [typeof(IntPtr), typeof(uint), lines.GetType(), typeof(int).MakeByRefType(), byRef], composition), false) &&
                lines.Count == 0 && string.IsNullOrEmpty((string?)composition[4]), "No active IME composition");
            foreach (var (name, value) in new[] { ("ColorUNDERLINE", 0xff000000U), ("ColorBKCOLOR", 0U) })
            {
                var field = imeNative.GetField(name, Declared)!;
                Require(Equals(field.GetValue(null), value), name);
                Record(field);
            }
        }
        finally { window.Close(); }

        // Exercise managed forwarding separately from the shared texture and desktop drag fixtures.
        using (var idle = (IDisposable)Activator.CreateInstance(owner)!)
        {
            var render = owner.GetProperty("RenderHandler", Declared)!;
            var previous = render.GetValue(idle);
            var receiver = (PaintReceiver)DispatchProxy.Create(render.PropertyType, typeof(PaintReceiver));
            render.SetValue(idle, receiver);
            try
            {
                var info = new AcceleratedPaintInfo(IntPtr.Zero, CefSharp.Enums.ColorType.Bgra8888);
                var dirty = new CefSharp.Structs.Rect(3, 4, 15, 16);
                Call(idle, "OnAcceleratedPaint", [typeof(bool), dirty.GetType(), typeof(AcceleratedPaintInfo)], true, dirty, info);
                Require(receiver.Received is [true, CefSharp.Structs.Rect rect, AcceleratedPaintInfo delivered] &&
                    rect.Equals(dirty) && ReferenceEquals(delivered, info), "Accelerated paint forwarding");
            }
            finally { render.SetValue(idle, previous); }

            // An unhosted control clones the supplied data without starting an OS drag.
            using var payload = CefSharp.DragData.Create();
            payload.FragmentText = "drag fixture";
            payload.FragmentHtml = "<b>drag fixture</b>";
            Require(Call(idle, "StartDragging", [typeof(IDragData), typeof(DragOperationsMask), typeof(int), typeof(int)],
                payload, DragOperationsMask.Copy, 12, 34) is true, "Managed drag accepted");
            var current = owner.GetField("currentDragData", Declared)!;
            using var copy = (IDragData)current.GetValue(idle)!;
            payload.FragmentText = "changed";
            Require(!ReferenceEquals(payload, copy) && copy.FragmentText == "drag fixture" &&
                copy.FragmentHtml == "<b>drag fixture</b>", "Independent drag snapshot");
            current.SetValue(idle, null);
        }
        Record(RuntimeCleanupProbe.VerifyFinalizer(owner, () =>
        {
            var idle = (IDisposable)Activator.CreateInstance(owner)!;
            var field = owner.GetField("managedCefBrowserAdapter", Declared)!;
            (field.GetValue(idle) as IDisposable)?.Dispose();
            Cef.RemoveDisposable(idle);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            return idle;
        }));
        Call(owner, "UnregisterShutdownHandler", Type.EmptyTypes);
        CefSharpSettings.ShutdownOnExit = false;
        var hwndType = Wpf("HwndHost.ChromiumWebBrowser");
        var hosted = (IWebBrowser)Activator.CreateInstance(hwndType, ["data:text/html,<title>host focus</title><input>"])!;
        using var hostedLifetime = (IDisposable)hosted;
        var host = (HwndHost)hosted;
        var sibling = new System.Windows.Controls.TextBox();
        var panel = new System.Windows.Controls.StackPanel();
        host.Height = 110;
        panel.Children.Add(host);
        panel.Children.Add(sibling);
        var parent = new Window { Left = -5000, Top = -5000, Width = 420, Height = 220, ShowInTaskbar = false, Content = panel };
        try
        {
            parent.Show();
            parent.Activate();
            Until(() => hosted.IsBrowserInitialized && hosted.CanExecuteJavascriptInMainFrame, "HwndHost browser initialization");
            var main = hosted.GetBrowser();
            var focus = hosted.FocusHandler;
            var life = hosted.LifeSpanHandler;
            Require(focus.GetType() == Wpf("HwndHost.FocusHandler") &&
                life.GetType() == Wpf("HwndHost.Internals.NoCloseLifespanHandler"), "HwndHost default handlers");
            Require(life.DoClose(hosted, main) && !main.IsDisposed, "Keep the primary browser open");
            Record(life.GetType().GetConstructor(Type.EmptyTypes)!);
            Record(life.GetType().GetMethod("DoClose", Declared)!);
            Require(focus.OnSetFocus(hosted, main, CefFocusSource.FocusSourceNavigation) &&
                !focus.OnSetFocus(hosted, main, CefFocusSource.FocusSourceSystem), "HwndHost focus source");

            void PageFocus(bool expected)
            {
                Until(() =>
                {
                    var check = hosted.EvaluateScriptAsync("document.hasFocus()");
                    Until(() => check.IsCompleted, "HwndHost page script");
                    return check.Result.Success && Equals(check.Result.Result, expected);
                }, "HwndHost page focus " + expected);
            }

            sibling.Focus();
            Until(() => sibling.IsKeyboardFocused, "HwndHost sibling initial focus");
            PageFocus(false);
            var request = new TraversalRequest(FocusNavigationDirection.First);
            Require(((IKeyboardInputSink)host).TabInto(request), "HwndHost TabInto");
            PageFocus(true);
            Record(hwndType.GetMethod("TabIntoCore", Declared)!);
            Keyboard.Focus(host);
            focus.OnGotFocus(hosted, main);
            PageFocus(true);
            focus.OnTakeFocus(hosted, main, true);
            Until(() => sibling.IsKeyboardFocused, "HwndHost next keyboard control");
            PageFocus(false);
            var changes = new List<bool>();
            host.GotKeyboardFocus += (_, _) => changes.Add(true);
            host.LostKeyboardFocus += (_, _) => changes.Add(false);
            Keyboard.Focus(host);
            PageFocus(true);
            Keyboard.Focus(sibling);
            PageFocus(false);
            Require(changes.SequenceEqual(new[] { true, false }), "HwndHost keyboard focus sequence");
            Record(hwndType.GetMethod("OnGotKeyboardFocus", Declared)!);
            Record(hwndType.GetMethod("OnLostKeyboardFocus", Declared)!);
            object?[] message = [host.Handle, 0x0007, IntPtr.Zero, IntPtr.Zero, false];
            Require(Equals(Call(host, "WndProc", [typeof(IntPtr), typeof(int), typeof(IntPtr), typeof(IntPtr),
                typeof(bool).MakeByRefType()], message), IntPtr.Zero) && message[4] is true, "HwndHost WM_SETFOCUS");
            PageFocus(true);
            Record(focus.GetType().GetConstructor(Type.EmptyTypes)!);
            foreach (string name in new[] { "OnGotFocus", "OnSetFocus", "OnTakeFocus" })
                Record(focus.GetType().GetMethod(name, Declared)!);
        }
        finally { parent.Close(); }
    }
}
#endif
