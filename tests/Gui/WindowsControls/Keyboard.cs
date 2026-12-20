using CefSharp;
using CefSharp.Wpf;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Range = CefSharp.Structs.Range;
using Rect = CefSharp.Structs.Rect;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private sealed class InputBrowser(string url) : ChromiumWebBrowser(url)
        {
            internal TaskCompletionSource<bool> Dragged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override bool StartDragging(IDragData data, CefSharp.Enums.DragOperationsMask allowedOps, int x, int y)
            {
                try
                {
                    using var stream = new System.IO.MemoryStream();
                    long length = data.GetFileContents(stream);
                    var image = data.Image;
                    Require(data.IsReadOnly && data.HasImage && length > 0 && length == stream.Length, "drag source data");
                    var png = image.GetAsPNG(1, true, out int w, out int h);
                    var jpeg = image.GetAsJPEG(1, 85, out int jw, out int jh);
                    var bitmap = image.GetAsBitmap(1, CefSharp.Enums.ColorType.Bgra8888,
                        CefSharp.Enums.AlphaType.PreMultiplied, out int bw, out int bh);
                    Dragged.TrySetResult(!image.IsEmpty && image.IsSame(image) && image.Width > 0 && image.Height > 0 &&
                        image.GetRepresentationInfo(1, out float scale, out int width, out int height) &&
                        scale > 0 && image.HasRepresentation(scale) && width == w && height == h &&
                        jw == w && jh == h && bw == w && bh == h && bitmap.Length == w * h * 4 &&
                        png[0] == 137 && png[1] == 80 && jpeg[0] == 255 && jpeg[1] == 216);
                }
                catch (Exception error) { Dragged.TrySetException(error); }
                var host = this.GetBrowser().GetHost();
                Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    host.DragSourceEndedAt(x, y, CefSharp.Enums.DragOperationsMask.None);
                    host.DragSourceSystemDragEnded();
                });
                return true;
            }

            internal readonly TaskCompletionSource<int> Characters = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal readonly TaskCompletionSource<bool> TextCursor = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void OnCursorChange(IntPtr handle, CefSharp.Enums.CursorType type, CefSharp.Structs.CursorInfo info)
            {
                base.OnCursorChange(handle, type, info);
                if (type == CefSharp.Enums.CursorType.IBeam && handle != IntPtr.Zero)
                {
                    TextCursor.TrySetResult(true);
                }
            }

            protected override void OnImeCompositionRangeChanged(Range selectedRange, Rect[] characterBounds)
            {
                base.OnImeCompositionRangeChanged(selectedRange, characterBounds);
                if (characterBounds.Length == 2 && characterBounds[0].Height > 0 && characterBounds[1].Width > 0 &&
                    selectedRange.To - selectedRange.From == 2)
                {
                    Characters.TrySetResult(characterBounds.Length);
                }
            }
        }

        private static async Task VerifyDragSourceAsync(InputBrowser view)
        {
            var setup = await view.EvaluateScriptAsPromiseAsync(@"
                const canvas = document.createElement('canvas');
                canvas.width = 64; canvas.height = 48;
                const c = canvas.getContext('2d');
                c.fillStyle = '#a34e67'; c.fillRect(0, 0, 64, 48);
                window.dragImage = new Image();
                dragImage.style = 'position:fixed;left:0;top:0;z-index:10000';
                document.body.append(dragImage);
                dragImage.src = canvas.toDataURL();
                await dragImage.decode();
                await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
                return true;");
            Require(setup.Result is true, "drag image ready");
            var host = view.GetBrowser().GetHost();
            var down = new MouseEvent(15, 15, CefEventFlags.None);
            host.SendMouseMoveEvent(down, false);
            host.SendMouseClickEvent(down, MouseButtonType.Left, false, 1);
            try
            {
                for (int x = 20; x <= 90 && !view.Dragged.Task.IsCompleted; x += 10)
                {
                    await Task.Delay(40);
                    host.SendMouseMoveEvent(new MouseEvent(x, 20, CefEventFlags.LeftMouseButton), false);
                }
                Require(await view.Dragged.Task.WaitAsync(TimeSpan.FromSeconds(5)), "drag image representations");
            }
            finally
            {
                host.SendMouseClickEvent(new MouseEvent(95, 20, CefEventFlags.None), MouseButtonType.Left, true, 1);
                await view.EvaluateScriptAsync("dragImage.remove()");
            }
        }

        private const string CreateEditor = @"
            window.editor = document.body.appendChild(document.createElement('input'));
            editor.style = 'position:fixed;left:8px;top:8px;width:220px;height:32px;font-size:18px;z-index:1';
            window.events = [];
            for (const type of ['keydown','keyup','compositionstart','compositionend'])
                editor.addEventListener(type, e => events.push(type));
            editor.focus();
            document.activeElement === editor";

        private static async Task WaitForValueAsync(IWebBrowser browser, string expected)
        {
            var clock = Stopwatch.StartNew();
            JavascriptResponse state;
            do
            {
                state = await browser.EvaluateScriptAsync("editor.value");
                if (state.Success && Equals(state.Result, expected)) { return; }
                await Task.Delay(30);
            } while (clock.Elapsed < TimeSpan.FromSeconds(5));
            throw new InvalidOperationException($"Expected '{expected}', got '{state.Result}'. {state.Message}");
        }

        private sealed class KeyInterceptor : IKeyboardHandler
        {
            internal TaskCompletionSource<bool> Intercepted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool OnPreKeyEvent(IWebBrowser view, IBrowser browser, KeyType type, int code, int native,
                CefEventFlags modifiers, bool system, ref bool shortcut)
            {
                if (type != KeyType.RawKeyDown || code != 'K') { return false; }
                shortcut = true;
                Intercepted.TrySetResult(!system);
                return true;
            }

            public bool OnKeyEvent(IWebBrowser view, IBrowser browser, KeyType type, int code, int native,
                CefEventFlags modifiers, bool system) => false;
        }

        private static async Task VerifyTouchAsync(IWebBrowser browser, IBrowserHost host)
        {
            await browser.EvaluateScriptAsync(@"window.touchProbe = [];
                document.addEventListener('pointerdown', e => {
                    e.preventDefault();
                    touchProbe.push(e.pointerType, e.clientX, e.clientY);
                }, { once: true, passive: false });");
            var touch = new CefSharp.Structs.TouchEvent
            {
                Id = 0, X = 35, Y = 25, RadiusX = 2, RadiusY = 2, Pressure = 1, Type = CefSharp.Enums.TouchEventType.Pressed,
                PointerType = CefSharp.Enums.PointerType.Touch
            };
            await Task.Delay(150);
            await Cef.UIThreadTaskFactory.StartNew(() => host.SendTouchEvent(touch));
            await Task.Delay(100);
            touch.Type = CefSharp.Enums.TouchEventType.Released;
            await Cef.UIThreadTaskFactory.StartNew(() => host.SendTouchEvent(touch));
            var observed = await browser.EvaluateScriptAsPromiseAsync(@"
                for (let i = 0; i < 100 && !touchProbe.length; i++) await new Promise(r => setTimeout(r, 20));
                return touchProbe.join(',');");
            Require(Equals(observed.Result, "touch,35,25"), $"touch coordinates {observed.Result} {observed.Message}");
        }

        private static async Task VerifyShortcutAsync(IWebBrowser browser, IBrowserHost host)
        {
            var previous = browser.KeyboardHandler;
            var keys = new KeyInterceptor();
            browser.KeyboardHandler = keys;
            try
            {
                host.SendKeyEvent(0x100, 'K', 0x250001);
                Require(await keys.Intercepted.Task.WaitAsync(TimeSpan.FromSeconds(5)), "intercept keyboard shortcut");
                host.SendKeyEvent(0x101, 'K', unchecked((int)0xc0250001));
            }
            finally { browser.KeyboardHandler = previous; }
        }

        private static async Task<object> VerifyInputAsync(InputBrowser browser)
        {
            var host = browser.GetBrowser().GetHost();
            browser.Focus();
            host.SetFocus(true);
            Require((await browser.EvaluateScriptAsync(CreateEditor)).Result is true, "editor focus");
            host.SendMouseMoveEvent(new MouseEvent(270, 120, CefEventFlags.None), false);
            host.SendMouseMoveEvent(new MouseEvent(30, 20, CefEventFlags.None), false);
            await Within(browser.TextCursor.Task, "WPF text cursor on editor hover");
            await VerifyShortcutAsync(browser, host);
            await VerifyTouchAsync(browser, host);
            host.SendKeyEvent(0x100, 'A', 0x1e0001);
            host.SendKeyEvent(0x102, 'a', 0x1e0001);
            host.SendKeyEvent(0x101, 'A', unchecked((int)0xc01e0001));
            host.SendKeyEvent(new KeyEvent { Type = KeyEventType.Char, WindowsKeyCode = 'b', NativeKeyCode = 0x300001 });
            await WaitForValueAsync(browser, "ab");

            var invalid = new Range(-1, -1);
            var underline = new CefSharp.Structs.CompositionUnderline(new Range(0, 2), 0xff122334, 0, true);
            host.ImeSetComposition("ni", new[] { underline }, invalid, new Range(2, 2));
            await WaitForValueAsync(browser, "abni");
            await Within(browser.Characters.Task, "IME composition character bounds");
            host.ImeCommitText("你", invalid, 0);
            await WaitForValueAsync(browser, "ab你");
            host.ImeSetComposition("x", Array.Empty<CefSharp.Structs.CompositionUnderline>(), invalid, new Range(1, 1));
            await WaitForValueAsync(browser, "ab你x");
            host.ImeCancelComposition();
            await WaitForValueAsync(browser, "ab你");
            host.ImeSetComposition("好", Array.Empty<CefSharp.Structs.CompositionUnderline>(), invalid, new Range(1, 1));
            await WaitForValueAsync(browser, "ab你好");
            host.ImeFinishComposingText(false);
            var state = await browser.EvaluateScriptAsPromiseAsync(@"
                for (let i = 0; i < 100 && events[events.length - 1] !== 'compositionend'; ++i)
                    await new Promise(resolve => setTimeout(resolve, 20));
                return events.join(',') + ':' + editor.value;", TimeSpan.FromSeconds(5));
            const string cycle = ",compositionstart,compositionend";
            Require(state.Success && Equals(state.Result, "keydown,keyup" + cycle + cycle + cycle + ":ab你好"),
                $"keyboard and composition event order {state.Result}");
            await browser.EvaluateScriptAsync("editor.remove()");
            return new { events = state.Result, bounds = await browser.Characters.Task, textCursor = await browser.TextCursor.Task };
        }
    }
}
