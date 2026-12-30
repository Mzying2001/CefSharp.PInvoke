#if LIVE_PROTOCOL
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Interop;
using CefSharp;
using CefSharp.Enums;
using CefSharp.OffScreen;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

public class DesktopInputDataProbe : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name != "TransformMousePoint") throw new MissingMethodException(method.Name);
        args![0] = new System.Windows.Point(13, 17);
        return null;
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
        var wpf = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.Wpf.dll"));
        var winForms = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.WinForms.dll"));
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        Type Wpf(string suffix) => wpf.GetType("CefSharp.Wpf." + suffix, true)!;
        var records = new List<object>();
        void Record(MethodBase method)
        {
            var type = method.DeclaringType!;
            records.Add(new { type = type.FullName, method.Name, id = $"{type.Assembly.GetName().Name}/0x{method.MetadataToken:x8}" });
        }
        object? Call(object target, string name, Type[] signature, params object?[] parameters)
        {
            var type = target as Type ?? target.GetType();
            MethodBase method = name == ".ctor" ? type.GetConstructor(declared, null, signature, null)! :
                type.GetMethod(name, declared, null, signature, null) ?? throw new MissingMethodException(type.FullName, name);
            var result = method is ConstructorInfo ctor ? ctor.Invoke(parameters) : method.Invoke(target is Type ? null : target, parameters);
            Record(method);
            return result;
        }
        void Expect(object? actual, object? expected)
        {
            if (!Equals(actual, expected)) throw new InvalidDataException($"Expected {expected}, observed {actual}");
        }
        void Layout(object value, params (string Name, object Value, int[] Native)[] fields)
        {
            var type = value.GetType();
            int[] expected = fields.SelectMany(f => f.Native).ToArray();
            Expect(Marshal.SizeOf(type), expected.Length * sizeof(int));
            int offset = 0;
            foreach (var (name, data, native) in fields)
            {
                var field = type.GetField(name, declared)!;
                Expect(Marshal.OffsetOf(type, name).ToInt32(), offset * sizeof(int));
                field.SetValue(value, data);
                Expect(field.GetValue(value), data);
                records.Add(new { type = type.FullName, name, offset });
                offset += native.Length;
            }
            IntPtr memory = Marshal.AllocHGlobal(expected.Length * sizeof(int));
            try
            {
                Marshal.StructureToPtr(value, memory, false);
                int[] actual = new int[expected.Length];
                Marshal.Copy(memory, actual, 0, actual.Length);
                if (!actual.SequenceEqual(expected)) throw new InvalidDataException("Native layout of " + type.FullName);
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
        Type integer = typeof(int);
        var point = Call(Wpf("Internals.ImeNative+POINT"), ".ctor", [integer, integer], -7, 21)!;
        var rect = Call(Wpf("Internals.ImeNative+RECT"), ".ctor", [integer, integer, integer, integer], -11, -5, 73, 91)!;
        Expect(point.GetType().GetField("X")!.GetValue(point), -7);
        Expect(point.GetType().GetField("Y")!.GetValue(point), 21);
        Expect(rect.GetType().GetField("Left")!.GetValue(rect), -11);
        Expect(rect.GetType().GetField("Top")!.GetValue(rect), -5);
        Expect(rect.GetType().GetField("Right")!.GetValue(rect), 73);
        Expect(rect.GetType().GetField("Bottom")!.GetValue(rect), 91);
        var pointFields = (Name: "ptCurrentPos", Value: point, Native: new[] { -7, 21 });
        var rectFields = (Name: "rcArea", Value: rect, Native: new[] { -11, -5, 73, 91 });
        Layout(point, ("X", -7, [-7]), ("Y", 21, [21]));
        Layout(rect, ("Left", -11, [-11]), ("Top", -5, [-5]), ("Right", 73, [73]), ("Bottom", 91, [91]));
        Layout(Activator.CreateInstance(Wpf("Internals.ImeNative+COMPOSITIONFORM"))!, ("dwStyle", 2, [2]), pointFields, rectFields);
        Layout(Activator.CreateInstance(Wpf("Internals.ImeNative+CANDIDATEFORM"))!,
            ("dwIndex", 3, [3]), ("dwStyle", 128, [128]), pointFields, rectFields);
        var rectType = Wpf("Internals.RectStruct");
        var inputRect = Activator.CreateInstance(rectType)!;
        Layout(inputRect, ("Left", -11, [-11]), ("Top", -5, [-5]), ("Right", 73, [73]), ("Bottom", 91, [91]));
        Expect(Call(rectType, "op_Implicit", [rectType], inputRect), new CefSharp.Structs.Rect(0, 0, 84, 96));

        Type text = typeof(string);
        IList<string> suggestions = ["first", "second"];
        var model = Call(Wpf("Handler.ContextMenuExecuteModel"), ".ctor",
            [typeof(CefMenuCommand), typeof(IList<string>), integer, integer, text, text], CefMenuCommand.Copy, suggestions, -7, 58, "sel", "fixture")!;
        foreach (var (name, value) in new (string, object)[]
        {
            ("MenuCommand", CefMenuCommand.Copy), ("DictionarySuggestions", suggestions),
            ("XCoord", -7), ("YCoord", 58), ("SelectionText", "sel"), ("MisspelledWord", "fixture")
        })
            Expect(Call(model, "get_" + name, []), value);

        Type control = typeof(Control);
        Type controlExtensions = winForms.GetType("CefSharp.WinForms.Internals.ControlExtensions", true)!;
        using (var detached = new TextBox())
        using (var form = new Form { StartPosition = FormStartPosition.Manual, Left = -5000, Top = -5000, ShowInTaskbar = false })
        using (var container = new UserControl { Dock = DockStyle.Fill })
        using (var left = new TextBox { TabIndex = 0, Top = 10 })
        using (var right = new TextBox { TabIndex = 1, Top = 40 })
        {
            form.Controls.Add(container);
            container.Controls.Add(left);
            container.Controls.Add(right);
            Expect(Call(controlExtensions, "Activate", [control], detached), false);
            Expect(Call(controlExtensions, "IsActiveControl", [control], detached), false);
            form.Show();
            Expect(Call(controlExtensions, "Activate", [control], left), true);
            Expect(Call(controlExtensions, "IsActiveControl", [control], left), true);
            Call(controlExtensions, "SelectNextControl", [control, typeof(bool)], left, true);
            Expect(Call(controlExtensions, "IsActiveControl", [control], right), true);
            Call(controlExtensions, "SelectNextControl", [control, typeof(bool)], right, false);
            Expect(Call(controlExtensions, "IsActiveControl", [control], left), true);
        }

        using var source = new HwndSource(new HwndSourceParameters("CefSharp input data fixture") { Width = 1, Height = 1 });
        var modifiers = Wpf("Internals.WpfExtensions");
        CefEventFlags keyFlags = CefEventFlags.None;
        foreach (var (key, value, side) in new[]
        {
            (Key.LeftCtrl, CefEventFlags.ControlDown, CefEventFlags.IsLeft),
            (Key.RightCtrl, CefEventFlags.ControlDown, CefEventFlags.IsRight),
            (Key.LeftAlt, CefEventFlags.AltDown, CefEventFlags.IsLeft),
            (Key.RightAlt, CefEventFlags.AltDown, CefEventFlags.IsRight),
            (Key.LeftShift, CefEventFlags.ShiftDown, CefEventFlags.IsLeft),
            (Key.RightShift, CefEventFlags.ShiftDown, CefEventFlags.IsRight)
        })
            if (Keyboard.IsKeyDown(key)) keyFlags |= value | side;
        Expect(Call(modifiers, "GetModifierKeys", [typeof(CefEventFlags)], CefEventFlags.LeftMouseButton), keyFlags | CefEventFlags.LeftMouseButton);
        var mouse = new MouseEventArgs(Mouse.PrimaryDevice, 0);
        CefEventFlags buttons = CefEventFlags.None;
        if (mouse.LeftButton == MouseButtonState.Pressed) buttons |= CefEventFlags.LeftMouseButton;
        if (mouse.MiddleButton == MouseButtonState.Pressed) buttons |= CefEventFlags.MiddleMouseButton;
        if (mouse.RightButton == MouseButtonState.Pressed) buttons |= CefEventFlags.RightMouseButton;
        Expect(Call(modifiers, "GetModifiers", [typeof(MouseEventArgs)], mouse), keyFlags | buttons);
        var keyboard = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.F2);
        Expect(Call(modifiers, "GetModifiers", [typeof(KeyEventArgs)], keyboard), keyFlags & ~(CefEventFlags.IsLeft | CefEventFlags.IsRight));

        CefSharpSettings.ShutdownOnExit = false;
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        try
        {
            const string link = "https://example.invalid/fixture";
            var data = new System.Windows.DataObject();
            using var url = new MemoryStream(Encoding.Unicode.GetBytes(link + "\0\0"));
            data.SetData("UniformResourceLocatorW", url);
            data.SetData(System.Windows.DataFormats.FileDrop, new[] { @"C:\fixture\data.txt" });
            data.SetData(System.Windows.DataFormats.Text, "selected text");
            data.SetData(System.Windows.DataFormats.Html, "<b>selected text</b>");
            var dragType = typeof(System.Windows.DragEventArgs);
            var ctor = dragType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
            var target = new System.Windows.Controls.Border();
            var drag = ctor.Invoke([data, System.Windows.DragDropKeyStates.None, System.Windows.DragDropEffects.Copy, target, new System.Windows.Point(4, 5)]);
            Expect(Call(modifiers, "GetModifiers", [dragType], drag), keyFlags);
            using var converted = (IDragData)Call(modifiers, "GetDragData", [dragType], drag)!;
            Expect(converted.IsFile, true);
            Expect(converted.IsLink, true);
            Expect(converted.IsFragment, true);
            Expect(converted.FileNames.Single(), "data.txt");
            Expect(converted.LinkUrl, link);
            Expect(converted.FragmentText, "selected text");
            Expect(converted.FragmentHtml, "<b>selected text</b>");

            Type controlType = Wpf("ChromiumWebBrowser");
            Type transformType = Wpf("Internals.IMousePositionTransform");
            Type experimental = Wpf("Experimental.ExperimentalExtensions");
            using var browser = (IDisposable)Activator.CreateInstance(controlType)!;
            var makeTransform = Wpf("Internals.MousePositionTransform").GetConstructor(Type.EmptyTypes)!;
            var makeNoOp = Wpf("Internals.NoOpMousePositionTransform").GetConstructor(Type.EmptyTypes)!;
            var positioned = makeTransform.Invoke(null);
            var unchanged = makeNoOp.Invoke(null);
            var update = transformType.GetMethod("UpdatePopupSizeAndPosition")!;
            object[] popup = [new CefSharp.Structs.Rect(90, 20, 30, 20), new CefSharp.Structs.Rect(0, 0, 100, 100)];
            Expect(update.Invoke(positioned, popup), new System.Windows.Point(70, 20));
            Expect(update.Invoke(unchanged, popup), new System.Windows.Point(90, 20));
            Record(makeTransform);
            Record(makeNoOp);

            const System.Windows.DragDropEffects copy = System.Windows.DragDropEffects.Copy;
            const System.Windows.DragDropEffects move = System.Windows.DragDropEffects.Move;
            var cursor = controlType.GetMethod("UpdateDragCursor", declared)!;
            var drop = controlType.GetMethod("GetDragOperationsMask", declared)!;
            var effect = controlType.GetField("currentDragDropEffects", declared)!;
            cursor.Invoke(browser, [DragOperationsMask.Copy]);
            Expect(effect.GetValue(browser), copy);
            Expect(drop.Invoke(browser, [copy | move, effect.GetValue(browser)]), DragOperationsMask.Copy);
            Expect(drop.Invoke(browser, [move, effect.GetValue(browser)]), DragOperationsMask.None);
            Expect(drop.Invoke(browser, [copy, null]), DragOperationsMask.None);
            Record(cursor);
            Record(drop);

            var property = controlType.GetProperty("MousePositionTransform", declared)!;
            Call(experimental, "UsePopupMouseTransform", [controlType], browser);
            Expect(property.GetValue(browser)!.GetType().Name, "MousePositionTransform");
            var transform = Create(transformType, typeof(DesktopInputDataProbe));
            Call(experimental, "UsePopupMouseTransform", [controlType, transformType], browser, transform);
            Expect(property.GetValue(browser), transform);
            object?[] pointArgs = [new System.Windows.Point(2, 3)];
            transformType.GetMethod("TransformMousePoint")!.Invoke(property.GetValue(browser), pointArgs);
            Expect(pointArgs[0], new System.Windows.Point(13, 17));
            Call(experimental, "UsePopupMouseTransform", [controlType, transformType], browser, null);
            transformType.GetMethod("TransformMousePoint")!.Invoke(property.GetValue(browser), pointArgs);
            Expect(pointArgs[0], new System.Windows.Point(13, 17));
        }
        finally { Cef.Shutdown(); }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
#endif
