using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class NativeWindowProbe
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr handle);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr handle, int index, int value);

    public static void Verify(List<object> records)
    {
        Type Resolve(string library, string type) =>
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll")).GetType(type, true)!;
        object? Invoke(MethodBase method, object? target, params object?[] args)
        {
            var value = method is ConstructorInfo c ? c.Invoke(args) : method.Invoke(target, args);
            var type = method.DeclaringType!;
            records.Add(new { type = type.FullName, name = method.Name,
                parameters = method.GetParameters().Select(p => p.ParameterType.Name) });
            return value;
        }

        using var form = new Form { StartPosition = FormStartPosition.Manual, Left = -5000, Top = -5000, ShowInTaskbar = false };
        using var first = new Panel { Size = new Size(200, 200) };
        using var second = new Panel { Size = new Size(200, 200) };
        using var child = new TextBox();
        form.Controls.Add(first);
        form.Controls.Add(second);
        first.Controls.Add(child);
        form.Show();

        var factory = Resolve("CefSharp.Core", "CefSharp.WindowInfo").GetMethod("Create", Type.EmptyTypes)!;
        var windowInfoType = Resolve("CefSharp.Core.Runtime", "CefSharp.Core.WindowInfo");
        using (var window = (IDisposable)Invoke(factory, null)!)
            ValidateWindowInfo(factory, windowInfoType, window, first);

        var source = Marshal.AllocHGlobal(8);
        var target = Marshal.AllocHGlobal(8);
        try
        {
            var core = Resolve("CefSharp.Core.Runtime", "CefSharp.Core.NativeMethodWrapper");
            var wrapper = Resolve("CefSharp.Core", "CefSharp.NativeMethodWrapper");
            foreach (var type in new[] { core, wrapper })
            {
                object? Call(string method, params object[] args) => Invoke(type.GetMethod(method)!, null, args);
                if (type.GetConstructor(Type.EmptyTypes) is ConstructorInfo ctor) Invoke(ctor, null);
                byte[] pattern = [0, 0xff, 127, 42, 10, 5, 14, 9];
                Marshal.Copy(pattern, 0, source, pattern.Length);
                Marshal.Copy(new byte[pattern.Length], 0, target, pattern.Length);
                Call("MemoryCopy", target + 1, source + 2, 4);
                var actual = new byte[pattern.Length];
                Marshal.Copy(target, actual, 0, actual.Length);
                if (!actual.SequenceEqual(new byte[] { 0, 127, 42, 10, 5, 0, 0, 0 }))
                    throw new InvalidDataException("Copy extent");
                SetFocus(child.Handle);
                if (Call("IsFocused", first.Handle) is not true || Call("IsFocused", second.Handle) is not false)
                    throw new InvalidDataException("Focus");
                Call("SetWindowParent", child.Handle, second.Handle);
                if (GetParent(child.Handle) != second.Handle) throw new InvalidDataException("Parent");
                Call("SetWindowPosition", child.Handle, 7, 11, 67, 39);
                if (child.Bounds != new Rectangle(7, 11, 67, 39))
                    throw new InvalidDataException("Window bounds " + child.Bounds);
                Call("SetWindowParent", child.Handle, first.Handle);
                const int styleIndex = -20, noActivate = 0x08000000;
                int style = GetWindowLong(child.Handle, styleIndex);
                SetWindowLong(child.Handle, styleIndex, style | noActivate);
                Call("RemoveExNoActivateStyle", child.Handle);
                if (GetWindowLong(child.Handle, styleIndex) != (style & ~noActivate)) throw new InvalidDataException("Style");
                if (!Equals(Call("LoadCursorFromLibCef", 0), IntPtr.Zero))
                    throw new InvalidDataException("Invalid cursor resource");
            }

            var bitmapType = Resolve("CefSharp.OffScreen", "CefSharp.OffScreen.BitmapBuffer");
            var gate = new object();
            var buffer = Invoke(bitmapType.GetConstructors().Single(), null, gate)!;
            object? BitmapCall(string name, params object[] args) => Invoke(
                bitmapType.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!, buffer, args);
            var rect = Activator.CreateInstance(Resolve("CefSharp", "CefSharp.Structs.Rect"), 0, 0, 2, 1)!;
            lock (gate) BitmapCall("UpdateBuffer", 2, 1, source, rect);
            if (!Equals(BitmapCall("get_Width"), 2) || !Equals(BitmapCall("get_Height"), 1) ||
                !Equals(BitmapCall("get_NumberOfBytes"), 8) || !Equals(BitmapCall("get_DirtyRect"), rect) ||
                !ReferenceEquals(BitmapCall("get_BitmapLock"), gate))
                throw new InvalidDataException("Bitmap dimensions");
            var copied = (byte[])BitmapCall("get_Buffer")!;
            var expected = new byte[8];
            Marshal.Copy(source, expected, 0, 8);
            if (!copied.SequenceEqual(expected)) throw new InvalidDataException("Bitmap bytes");
            using var image = (Bitmap)BitmapCall("CreateBitmap")!;
            if (image.Width != 2 || image.Height != 1) throw new InvalidDataException("Bitmap snapshot");
        }
        finally
        {
            Marshal.FreeHGlobal(source);
            Marshal.FreeHGlobal(target);
            form.Close();
        }
    }

    private static void ValidateWindowInfo(MethodInfo factory, Type type, IDisposable window, Panel parent)
    {
        using var other = (IDisposable)factory.Invoke(null, null)!;
        if (window.GetType() != type || other.GetType() != type || ReferenceEquals(window, other))
            throw new InvalidDataException("WindowInfo factory identity");

        object? Read(IDisposable target, string name) => type.GetProperty(name)!.GetValue(target);
        void Expect(IDisposable target, string name, object value)
        {
            var actual = Read(target, name);
            if (!Equals(actual, value))
                throw new InvalidDataException($"WindowInfo {name}: expected {value}, observed {actual}");
        }

        Expect(window, "ParentWindowHandle", IntPtr.Zero);
        Expect(window, "WindowHandle", IntPtr.Zero);
        Expect(window, "WindowlessRenderingEnabled", false);
        Expect(window, "Width", 0);
        Expect(window, "Height", 0);
        type.GetMethod("SetAsChild", [typeof(IntPtr)])!.Invoke(window, [parent.Handle]);
        Expect(window, "ParentWindowHandle", parent.Handle);
        Expect(window, "X", 0);
        Expect(window, "Y", 0);
        Expect(window, "Width", parent.ClientSize.Width);
        Expect(window, "Height", parent.ClientSize.Height);
        Expect(window, "WindowlessRenderingEnabled", false);
        type.GetMethod("SetAsWindowless", [typeof(IntPtr)])!.Invoke(window, [parent.Handle]);
        Expect(window, "ParentWindowHandle", parent.Handle);
        Expect(window, "WindowlessRenderingEnabled", true);
        Expect(other, "ParentWindowHandle", IntPtr.Zero);
        Expect(other, "WindowlessRenderingEnabled", false);
        window.Dispose();
    }
}
