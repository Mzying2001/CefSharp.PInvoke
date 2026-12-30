using CefSharp;
using CefSharp.Enums;
using CefSharp.Wpf;
using CefSharp.Wpf.Internals;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Rect = CefSharp.Structs.Rect;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private sealed class RoutedKeyboard(ChromiumWebBrowser owner) : IWpfKeyboardHandler
        {
            internal HwndSource? Source;
            internal int KeyCount, TextCount;
            internal bool Released;
            public void Setup(HwndSource source) => Source = source;
            public void HandleKeyPress(KeyEventArgs args)
            {
                if (args.Key != Key.J) return;
                owner.GetBrowser().GetHost().SendKeyEvent(new KeyEvent
                {
                    WindowsKeyCode = 'J',
                    Type = args.RoutedEvent == Keyboard.PreviewKeyDownEvent ? KeyEventType.RawKeyDown : KeyEventType.KeyUp
                });
                KeyCount++;
                args.Handled = true;
            }
            public void HandleTextInput(TextCompositionEventArgs args)
            {
                if (args.Text != "j") return;
                owner.GetBrowser().GetHost().SendKeyEvent(new KeyEvent { WindowsKeyCode = 'j', Type = KeyEventType.Char });
                TextCount++;
                args.Handled = true;
            }
            public void Dispose() => Released = true;
        }

        private static void VerifyPopupCoordinates()
        {
            foreach (int dpi in new[] { 96, 144 })
            {
                int Pixel(int value) => value * dpi / 96;
                IMousePositionTransform transform = new MousePositionTransform();
                var view = new Rect(0, 0, Pixel(320), Pixel(240));
                var popup = new Rect(Pixel(280), Pixel(220), Pixel(80), Pixel(60));
                var adjusted = transform.UpdatePopupSizeAndPosition(popup, view);
                Require(adjusted == new Point(Pixel(240), Pixel(160) - 20), "adjusted popup origin");
                transform.OnPopupShow(true);
                var input = adjusted + new Vector(5, 5);
                var point = input;
                transform.TransformMousePoint(ref point);
                Require(point == new Point(popup.X + 5, popup.Y + 5), "popup hit test");
                point = new Point(1, 1);
                transform.TransformMousePoint(ref point);
                Require(point == new Point(1, 1), "outside popup");
                transform.OnPopupShow(false);
                point = input;
                transform.TransformMousePoint(ref point);
                Require(point == input, "closed popup coordinates");
            }
        }

        private sealed class FrameBrowser(string url, bool texture) : ChromiumWebBrowser(url)
        {
            internal readonly SharedOffScreen.WindowlessFrames Frames = new();

            protected override IWindowInfo CreateOffscreenBrowserWindowInfo(IntPtr handle)
            {
                var window = base.CreateOffscreenBrowserWindowInfo(handle);
                window.ExternalBeginFrameEnabled = !texture;
                window.SharedTextureEnabled = texture;
                return window;
            }

            protected override Rect GetViewRect() => Frames.Measure();

            protected override CefSharp.Structs.ScreenInfo? GetScreenInfo()
            {
                var info = base.GetScreenInfo();
                if (info is { } screen)
                {
                    screen.DeviceScaleFactor = 1;
                    info = screen;
                }
                Frames.Screen(info);
                return info;
            }
        }

        private sealed class FrameHandler(SharedOffScreen.WindowlessFrames frames, SharedOffScreen.TextureFrame? texture) : CefSharp.Wpf.IRenderHandler
        {
            public void OnPaint(bool popup, Rect dirty, IntPtr buffer, int width, int height, System.Windows.Controls.Image image)
            {
                if (popup) { return; }
                if (texture != null) { texture.Software(buffer, width, height); }
                else { frames.Paint(dirty, buffer, width, height); }
            }

            public void OnAcceleratedPaint(bool popup, Rect dirty, AcceleratedPaintInfo info)
            {
                if (!popup) { texture?.Accelerated(dirty, info); }
            }
            public void Dispose() { }
        }

        private static async Task VerifyWindowlessAsync(Window owner, string url, List<string> results, SharedOffScreen.TextureFrame? texture)
        {
            using var view = new FrameBrowser(url + "?wpf-frames=1", texture != null);
            view.RenderHandler = new FrameHandler(view.Frames, texture);
            var shell = new Window { Owner = owner, Content = view, Width = 320, Height = 240 };
            var initial = view.WaitForInitialLoadAsync();
            shell.Show();
            try
            {
                Require((await initial.WaitAsync(TimeSpan.FromSeconds(10))).Success, "WPF frame navigation");
                if (texture == null) { await view.Frames.VerifyAsync(view, "wpf", results); }
                else { await texture.WaitAsync(); }
            }
            finally { shell.Close(); }
        }

        private static async Task VerifyHooksAsync(Window owner, string url, List<string> results)
        {
            await VerifyWindowlessAsync(owner, url, results, null);
            VerifyPopupCoordinates();
            using (var popup = new InputBrowser(url + "?popup-input=1"))
            {
                var window = new Window { Owner = owner, Content = popup, Width = 320, Height = 240 };
                var load = popup.WaitForInitialLoadAsync();
                window.Show();
                try
                {
                    Require((await load.WaitAsync(TimeSpan.FromSeconds(10))).Success, "WPF popup navigation");
                    await SharedOffScreen.ImageDrag.VerifyDropAsync(popup);
                    await popup.Render.VerifyAsync(popup, results);
                }
                finally { window.Close(); }
            }
            using var view = new ChromiumWebBrowser(url + "?hooks=1");
            IWpfWebBrowser control = view;
            var keyboard = new RoutedKeyboard(view);
            view.WpfKeyboardHandler.Dispose();
            view.WpfKeyboardHandler = keyboard;
            var shell = new Window { Owner = owner, Content = view, Width = 320, Height = 240 };
            var initial = view.WaitForInitialLoadAsync();
            int paints = 0, modes = 0;
            void Paint(object? sender, CefSharp.Wpf.PaintEventArgs e)
            {
                if (sender == view && !e.IsPopup && e.Width > 0 && e.Height > 0 && e.Buffer != IntPtr.Zero)
                    Interlocked.Increment(ref paints);
            }
            void Mode(object? sender, VirtualKeyboardRequestedEventArgs e)
            {
                if (sender == view && e.TextInputMode == TextInputMode.Text && e.Browser.Identifier == view.BrowserCore.Identifier)
                    Interlocked.Increment(ref modes);
            }
            control.Paint += Paint;
            control.VirtualKeyboardRequested += Mode;
            shell.Show();
            try
            {
                Require((await initial.WaitAsync(TimeSpan.FromSeconds(10))).Success, "hooks initial load");
                Require(keyboard.Source != null && keyboard.Source == PresentationSource.FromVisual(view), "keyboard source");
                await SharedOffScreen.BrowserScenario.WaitForScriptContextAsync(view);
                view.Focus();
                var host = view.GetBrowser().GetHost();
                host.SetFocus(true);
                await view.EvaluateScriptAsync("""
                    document.body.innerHTML = '<input inputmode=text style="width:150px;height:60px">';
                    window.field=document.querySelector('input');window.keys=[];
                    for(const type of ['keydown','keyup'])field.addEventListener(type,e=>keys.push(e.type));
                    field.focus();true
                    """);
                async Task Tap()
                {
                    var touch = new CefSharp.Structs.TouchEvent { Id = 1, X = 20, Y = 20, Pressure = 1,
                        RadiusX = 2, RadiusY = 2, PointerType = PointerType.Touch, Type = TouchEventType.Pressed };
                    host.SendTouchEvent(touch);
                    await Task.Delay(80);
                    touch.Type = TouchEventType.Released;
                    host.SendTouchEvent(touch);
                }
                await Tap();
                void KeyPress(RoutedEvent routed) => view.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                    keyboard.Source!, Environment.TickCount, Key.J) { RoutedEvent = routed });
                KeyPress(Keyboard.PreviewKeyDownEvent);
                view.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
                    new TextComposition(InputManager.Current, view, "j")) { RoutedEvent = TextCompositionManager.PreviewTextInputEvent });
                KeyPress(Keyboard.PreviewKeyUpEvent);
                for (int i = 0; ; i++)
                {
                    var state = await view.EvaluateScriptAsync("field.value+':'+keys.join(',')");
                    if (state.Result is "j:keydown,keyup" && paints > 0 && modes > 0) break;
                    if (i == 100) throw new TimeoutException($"WPF hooks {state.Result} {paints}/{modes} {keyboard.KeyCount}/{keyboard.TextCount}");
                    await Task.Delay(25);
                }
                Require(keyboard.KeyCount == 2 && keyboard.TextCount == 1, "keyboard hook dispatch");
                control.Paint -= Paint;
                control.VirtualKeyboardRequested -= Mode;
                var livePaint = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var liveMode = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                control.Paint += (_, e) => livePaint.TrySetResult(!e.IsPopup && e.Buffer != IntPtr.Zero);
                control.VirtualKeyboardRequested += (_, e) =>
                {
                    if (e.TextInputMode == TextInputMode.Text) liveMode.TrySetResult(true);
                };
                int before = paints, requested = modes;
                await view.EvaluateScriptAsync("field.blur();document.body.style.background='green';true");
                await Task.Delay(100);
                await Tap();
                await Within(Task.WhenAll(livePaint.Task, liveMode.Task), "WPF event witnesses");
                Require(paints == before && modes == requested, "detached WPF events");
            }
            finally { shell.Close(); }
            view.Dispose();
            Require(keyboard.Released, "keyboard hook release");
            results.Add("wpf.hooks");
        }
    }
}
