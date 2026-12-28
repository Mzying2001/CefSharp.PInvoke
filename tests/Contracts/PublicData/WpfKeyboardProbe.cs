#if LIVE_PROTOCOL
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using CefSharp;
using CefSharp.Internals;
using CefSharp.OffScreen;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

internal static class WpfKeyboardProbe
{
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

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
            Call(ime, "Dispose", []);
            Require(installed.GetValue(ime) is false, "IME hook detached");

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
    }
}
#endif
