using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Image = System.Windows.Controls.Image;

internal static class RenderHandlerProbe
{
    public static void Verify(List<object> records)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type Resolve(string library, string name) =>
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp." + library + ".dll")).GetType("CefSharp." + name, true)!;
        var common = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.dll"));
        Type Common(string name) => common.GetType("CefSharp." + name, true)!;
        object Rect(int x, int y, int w, int h) => Activator.CreateInstance(Common("Structs.Rect"), x, y, w, h)!;
        object EnumOf(string name, string value) => Enum.Parse(Common(name), value);
        void Record(MemberInfo method)
        {
            var type = method.DeclaringType!;
            records.Add(new { type = type.FullName, method.Name,
                id = $"{type.Assembly.GetName().Name}/0x{method.MetadataToken:x8}" });
        }
        object? Invoke(MethodBase method, object target, params object?[] args)
        {
            var value = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target, args);
            Record(method);
            return value;
        }
        object? Call(object target, string name, params object?[] args)
        {
            var type = target.GetType();
            var method = type.GetMethods(flags).Single(m => m.Name == name && m.GetParameters().Length == args.Length);
            return Invoke(method, target, args);
        }
        object Create(Type type, params object?[] args) => Invoke(type.GetConstructors().Single(), type, args)!;
        void Check(object target, string name, object? expected, params object?[] args)
        {
            var actual = Call(target, name, args);
            if (!Equals(actual, expected)) throw new InvalidDataException($"{name}: {actual} vs {expected}");
        }

        byte[] first = [3, 7, 11, 255, 17, 19, 21, 255, 23, 27, 31, 255, 37, 39, 41, 255];
        byte[] second = [43, 47, 51, 255, 53, 57, 61, 255, 67, 69, 71, 255, 73, 77, 81, 255];
        IntPtr buffer = Marshal.AllocHGlobal(first.Length);
        try
        {
            var browser = Resolve("OffScreen", "OffScreen.ChromiumWebBrowser");
            var ctor = browser.GetConstructors().Single(c => c.GetParameters()[0].ParameterType == typeof(string));
            using var view = (IDisposable)ctor.Invoke(["about:blank", null, null, false, null, true]);
            browser.GetProperty("Size")!.SetValue(view, new Size(320, 200));
            browser.GetProperty("DeviceScaleFactor")!.SetValue(view, 1.25f);
            var renderer = (IDisposable)Create(Resolve("OffScreen", "OffScreen.DefaultRenderHandler"), view);
            try
            {
                var bitmapLock = renderer.GetType().GetField("BitmapLock", flags)!;
                var gate = bitmapLock.GetValue(renderer);
                if (gate == null) throw new InvalidDataException("Renderer bitmap lock");
                Check(renderer, "GetViewRect", Rect(0, 0, 320, 200));
                var screen = Call(renderer, "GetScreenInfo")!;
                if (!Equals(screen.GetType().GetProperty("DeviceScaleFactor")!.GetValue(screen), 1.25f))
                    throw new InvalidDataException("DPI");
                object?[] point = [12, 17, 0, 0];
                Check(renderer, "GetScreenPoint", false, point);
                if (!Equals(point[2], 12) || !Equals(point[3], 17)) throw new InvalidDataException("Point");
                Check(renderer, "get_PopupOpen", false);
                Call(renderer, "set_PopupOpen", true);
                Check(renderer, "get_PopupOpen", true);
                Call(renderer, "OnPopupShow", false);
                Check(renderer, "get_PopupOpen", false);
                Call(renderer, "OnPopupSize", Rect(3, 9, 2, 2));
                Check(renderer, "get_PopupSize", new Size(2, 2));
                Check(renderer, "get_PopupPosition", new Point(3, 9));
                foreach (var (kind, pixels) in new[] { ("View", first), ("Popup", second) })
                {
                    Marshal.Copy(pixels, 0, buffer, pixels.Length);
                    Call(renderer, "OnPaint", EnumOf("PaintElementType", kind), Rect(0, 0, 2, 2), buffer, 2, 2);
                    var bitmap = Call(renderer, kind == "View" ? "get_BitmapBuffer" : "get_PopupBuffer")!;
                    if (!ReferenceEquals(bitmap.GetType().GetProperty("BitmapLock")!.GetValue(bitmap), gate))
                        throw new InvalidDataException(kind + " bitmap lock");
                    if (!((byte[])bitmap.GetType().GetProperty("Buffer")!.GetValue(bitmap)!).SequenceEqual(pixels))
                        throw new InvalidDataException(kind + " pixels");
                }
                Record(bitmapLock);
                var mask = EnumOf("Enums.DragOperationsMask", "None");
                Check(renderer, "StartDragging", false, null, mask, 1, 2);
                Call(renderer, "UpdateDragCursor", mask);
                Call(renderer, "OnCursorChange", IntPtr.Zero, EnumOf("Enums.CursorType", "Pointer"), Activator.CreateInstance(Common("Structs.CursorInfo")));
                Call(renderer, "OnImeCompositionRangeChanged", Activator.CreateInstance(Common("Structs.Range")), Array.CreateInstance(Common("Structs.Rect"), 0));
                Call(renderer, "OnVirtualKeyboardRequested", null, EnumOf("Enums.TextInputMode", "None"));
                var acceleration = Common("AcceleratedPaintInfo");
                var paint = Activator.CreateInstance(acceleration, IntPtr.Zero, EnumOf("Enums.ColorType", "Bgra8888"));
                Call(renderer, "OnAcceleratedPaint", EnumOf("PaintElementType", "View"), Rect(0, 0, 2, 2), paint);
                Check(renderer, "get_PopupOpen", false);
            }
            finally { Call(renderer, "Dispose"); }
            Check(renderer, "get_BitmapBuffer", null);
            Check(renderer, "get_PopupBuffer", null);
            Check(renderer, "GetViewRect", Rect(0, 0, 1, 1));

            foreach (var name in new[] { "WritableBitmapRenderHandler", "InteropBitmapRenderHandler", "AllocHGlobalWritableBitmapRenderHandler" })
            {
                var type = Resolve("Wpf", "Wpf.Rendering." + name);
                object handler = name == "InteropBitmapRenderHandler" ? Create(type, DispatcherPriority.Render)
                    : Create(type, 96d, 96d, true, DispatcherPriority.Render);
                var target = new Image();
                var popup = new Image();
                var contract = type.GetInterfaces().Single(t => t.Name == "IRenderHandler");
                if (name == "WritableBitmapRenderHandler")
                {
                    bool saved = (bool)Call(handler, "get_CopyOnlyDirtyRect")!;
                    Call(handler, "set_CopyOnlyDirtyRect", !saved);
                    Check(handler, "get_CopyOnlyDirtyRect", !saved);
                    Call(handler, "set_CopyOnlyDirtyRect", saved);
                }
                try
                {
                    Check(handler, "get_IsDisposed", false);
                    foreach (var (isPopup, image, pixels) in new[] { (false, target, first), (true, popup, second) })
                    {
                        Marshal.Copy(pixels, 0, buffer, pixels.Length);
                        contract.GetMethod("OnPaint")!.Invoke(handler, [isPopup, Rect(0, 0, 2, 2), buffer, 2, 2, image]);
                        image.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                        var bitmap = (BitmapSource)image.Source;
                        var actual = new byte[pixels.Length];
                        bitmap.CopyPixels(actual, 8, 0);
                        if (bitmap.PixelWidth != 2 || bitmap.PixelHeight != 2 || !actual.SequenceEqual(pixels))
                            throw new InvalidDataException(name + " pixels");
                    }
                    if (type.BaseType?.Name == "AbstractRenderHandler")
                    {
                        Record(type.BaseType.GetMethod("OnPaint", flags)!);
                        Record(type.BaseType.GetMethod("CreateOrUpdateBitmap", flags)!);
                        Record(type.GetMethod("CreateOrUpdateBitmap", flags)!);
                        Record(type.BaseType.GetConstructor(flags, null, Type.EmptyTypes, null)!);
                        using var map = MemoryMappedFile.CreateNew(null, 16);
                        using var accessor = map.CreateViewAccessor();
                        var mappedHandle = map.SafeMemoryMappedFileHandle;
                        var viewHandle = accessor.SafeMemoryMappedViewHandle;
                        object?[] mapping = [map, accessor];
                        Call(handler, "ReleaseMemoryMappedView", mapping);
                        if (mapping[0] != null || mapping[1] != null || !mappedHandle.IsClosed || !viewHandle.IsClosed)
                            throw new InvalidDataException(name + " mapping");
                        var paint = Activator.CreateInstance(Common("AcceleratedPaintInfo"), IntPtr.Zero, EnumOf("Enums.ColorType", "Bgra8888"));
                        Call(handler, "OnAcceleratedPaint", false, Rect(0, 0, 2, 2), paint);
                        if (name == "InteropBitmapRenderHandler")
                        {
                            var owner = type.BaseType;
                            var gate = owner.GetField("lockObject", flags)!;
                            if (gate.GetValue(handler) is not object sync || ReferenceEquals(sync, handler))
                                throw new InvalidDataException("Bitmap synchronization state");
                            Record(gate);
                            var priority = owner.GetField("dispatcherPriority", flags)!;
                            if (!Equals(priority.GetValue(handler), DispatcherPriority.Render))
                                throw new InvalidDataException("Bitmap dispatcher priority");
                            Record(priority);
                            foreach (var (layer, pixels) in new[] { ("view", first), ("popup", second) })
                            {
                                var size = owner.GetField(layer + "Size", flags)!;
                                var mappingField = owner.GetField(layer + "MemoryMappedFile", flags)!;
                                var accessorField = owner.GetField(layer + "MemoryMappedViewAccessor", flags)!;
                                var actual = new byte[pixels.Length];
                                if (!Equals(size.GetValue(handler), new System.Windows.Size(2, 2)) ||
                                    mappingField.GetValue(handler) is not MemoryMappedFile layerMap || layerMap.SafeMemoryMappedFileHandle.IsClosed ||
                                    accessorField.GetValue(handler) is not MemoryMappedViewAccessor layerView ||
                                    layerView.ReadArray(0, actual, 0, actual.Length) != actual.Length || !pixels.SequenceEqual(actual))
                                    throw new InvalidDataException(name + " " + layer + " bitmap mapping");
                                Record(size);
                                Record(mappingField);
                                Record(accessorField);
                            }
                        }
                    }
                }
                finally { Call(handler, "Dispose"); }
                Check(handler, "get_IsDisposed", true);
                var disposal = type.GetMethod("Dispose", flags, null, [typeof(bool)], null)!;
                Invoke(disposal, handler, true);
                Check(handler, "get_IsDisposed", true);
                var ignored = new Image();
                contract.GetMethod("OnPaint")!.Invoke(handler, [false, Rect(0, 0, 2, 2), buffer, 2, 2, ignored]);
                ignored.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                if (ignored.Source != null) throw new InvalidDataException("Disposed paint");
            }
            view.Dispose();
            var wpfBrowser = Resolve("Wpf", "Wpf.ChromiumWebBrowser");
            using var wpfView = (IDisposable)wpfBrowser.GetConstructor([typeof(string)])!.Invoke(["about:blank"]);
            foreach (string name in new[] { "DirectWritableBitmapRenderHandler", "Experimental.ByteArrayWritableBitmapRenderHandler",
                         "Experimental.CompositionTargetRenderHandler" })
            {
                var type = Resolve("Wpf", "Wpf.Rendering." + name);
                bool composition = name.EndsWith("CompositionTargetRenderHandler", StringComparison.Ordinal);
                using var handler = (IDisposable)(composition
                    ? Create(type, wpfView, 96d, 96d)
                    : Create(type, 96d, 96d, true, DispatcherPriority.Render));
                var onPaint = type.GetInterfaces().Single(t => t.Name == "IRenderHandler").GetMethod("OnPaint")!;
                foreach (var (isPopup, pixels) in new[] { (false, first), (true, second) })
                {
                    var image = new Image();
                    Marshal.Copy(pixels, 0, buffer, pixels.Length);
                    onPaint.Invoke(handler, [isPopup, Rect(0, 0, 2, 2), buffer, 2, 2, image]);
                    if (composition) type.GetMethod("OnRendering", flags)!.Invoke(handler, [null, EventArgs.Empty]);
                    image.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
                    var actual = new byte[pixels.Length];
                    if (image.Source is not BitmapSource bitmap)
                        throw new InvalidDataException(name + " bitmap");
                    bitmap.CopyPixels(actual, 8, 0);
                    if (bitmap.PixelWidth != 2 || bitmap.PixelHeight != 2 || !actual.SequenceEqual(pixels))
                        throw new InvalidDataException(name + " pixels");
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
