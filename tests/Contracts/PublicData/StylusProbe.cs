#if LIVE_PROTOCOL
using CefSharp;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Point = System.Drawing.Point;

internal static class StylusProbe
{
    // POINTER_TYPE_INFO with the POINTER_PEN_INFO variant on win-x64.
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct Pen
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public int PointerType;
        [FieldOffset(12)] public int PointerId;
        [FieldOffset(20)] public int Flags;
        [FieldOffset(40)] public Point Position;
        [FieldOffset(108)] public int Mask;
        [FieldOffset(112)] public int Pressure;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateSyntheticPointerDevice(int type, int count, int mode);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectSyntheticPointerInput(nint device, ref Pen pen, int count);
    [DllImport("user32.dll")]
    private static extern void DestroySyntheticPointerDevice(nint device);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);

    internal static void Observe(List<object> records)
    {
        nint device = CreateSyntheticPointerDevice(3, 1, 3);
        if (device == 0) throw new System.ComponentModel.Win32Exception();
        var window = new Window { Width = 520, Height = 420, Topmost = true, Left = 0, Top = 0, WindowStyle = WindowStyle.None, Title = "CefSharp stylus" };
        try
        {
            var type = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.Wpf.dll"))
                .GetType("CefSharp.Wpf.Experimental.ChromiumWebBrowserWithTouchSupport", true)!;
            var view = (FrameworkElement)Activator.CreateInstance(type)!;
            using var lifetime = (IDisposable)view;
            var browser = (IWebBrowser)view;
            type.GetProperty("Address")!.SetValue(view, "data:text/html,<body style='touch-action:none'>Pen</body>");
            window.Content = view;
            window.Show();
            var hwnd = new WindowInteropHelper(window).Handle;
            Wait(() => browser.IsBrowserInitialized && browser.CanExecuteJavascriptInMainFrame && !browser.IsLoading);
            Script("""
                window.pen = [];
                window.record = e => {
                    if (e.pointerType === 'pen' && (e.type !== 'pointermove' || e.buttons))
                        pen.push([e.type,Math.round(e.clientX),Math.round(e.clientY),e.pointerId]);
                };
                for (const name of ['pointerdown','pointermove','pointerup']) addEventListener(name, record);
                true
                """);
            var points = new List<double[]>();
            int? id = null;
            void Record(object sender, StylusEventArgs e)
            {
                if (!e.Handled || e.StylusDevice.TabletDevice.Type != TabletDeviceType.Stylus) return;
                var point = e.GetPosition(view);
                id ??= e.StylusDevice.Id;
                string name = "On" + e.RoutedEvent.Name;
                var method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!;
                if (id != e.StylusDevice.Id) throw new InvalidDataException("Pen changed");
                var sent = e.GetStylusPoints(view).Single();
                points.Add([sent.X, sent.Y]);
                records.Add(new { type = type.FullName, method.Name, id = $"CefSharp.Wpf/0x{method.MetadataToken:x8}",
                    source = "synthetic pen", x = Math.Round(point.X), y = Math.Round(point.Y),
                    sentX = Math.Round(sent.X), sentY = Math.Round(sent.Y), captured = view.IsStylusCaptured });
            }
            StylusDownEventHandler down = Record;
            StylusEventHandler other = Record;
            view.AddHandler(Stylus.StylusDownEvent, down, true);
            view.AddHandler(Stylus.StylusMoveEvent, other, true);
            view.AddHandler(Stylus.StylusUpEvent, other, true);
            try
            {
                Input(240, 0x20002);
                Input(240, 0x10006);
                Input(340, 0x20006);
                Input(340, 0x40002);
            }
            finally
            {
                view.RemoveHandler(Stylus.StylusDownEvent, down);
                view.RemoveHandler(Stylus.StylusMoveEvent, other);
                view.RemoveHandler(Stylus.StylusUpEvent, other);
            }
            string result = Script("JSON.stringify(pen)");
            if (records.Count != 3 || points.Any(p => p[0] < 0 || p[1] < 0) || view.IsStylusCaptured || Script($$"""
                const expected = {{System.Text.Json.JsonSerializer.Serialize(points)}};
                pen.length === 3 && pen.every(([name,x,y,id],i) =>
                    name === ['pointerdown','pointermove','pointerup'][i] &&
                    Math.abs(x-expected[i][0]) <= 1 && Math.abs(y-expected[i][1]) <= 1 && id === pen[0][3])
                """) != "True")
                throw new InvalidDataException(result + System.Text.Json.JsonSerializer.Serialize(records));

            Input(240, 0x10006);
            Input(340, 0x20006);
            Input(340, 0x40002);
            if (records.Count != 3 || Script("pen.length") != "6" || view.IsStylusCaptured)
                throw new InvalidDataException("Pen handler removal");

            void Input(int x, int flags)
            {
                var screen = view.PointToScreen(new System.Windows.Point(x, 300));
                var position = new Point((int)screen.X, (int)screen.Y);
                if (WindowFromPoint(position) != hwnd) throw new InvalidOperationException("Stylus window obscured");
                var pen = new Pen { Type = 3, PointerType = 3, PointerId = 1, Flags = flags, Position = position,
                    Mask = 1, Pressure = flags == 0x40002 ? 0 : 512 };
                if (!InjectSyntheticPointerInput(device, ref pen, 1)) throw new System.ComponentModel.Win32Exception();
                long until = Environment.TickCount64 + 150;
                Wait(() => Environment.TickCount64 >= until);
            }
            string Script(string code)
            {
                var task = browser.EvaluateScriptAsync(code);
                Wait(() => task.IsCompleted);
                var response = task.GetAwaiter().GetResult();
                if (!response.Success) throw new InvalidDataException(response.Message);
                return response.Result.ToString()!;
            }
        }
        finally
        {
            DestroySyntheticPointerDevice(device);
            window.Close();
        }
    }

    private static void Wait(Func<bool> done)
    {
        long end = Environment.TickCount64 + 10000;
        while (!done())
        {
            if (Environment.TickCount64 >= end) throw new TimeoutException("Stylus fixture");
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(5);
        }
    }
}
#endif
