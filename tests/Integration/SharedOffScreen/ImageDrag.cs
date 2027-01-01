using CefSharp;
using CefSharp.Enums;
using CefSharp.OffScreen;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class ImageDrag
    {
        private readonly TaskCompletionSource<bool> completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void Require(bool success, string message)
        {
            if (!success) { throw new InvalidOperationException(message); }
        }

        private readonly Action<IDragData> consume;

        public ImageDrag(Action<IDragData> consume = null) => this.consume = consume;

        public static byte[] Inspect(IDragData data)
        {
            using var stream = new MemoryStream();
            long length = data.GetFileContents(stream);
            Require(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && data.IsReadOnly && data.HasImage &&
                length > 0 && length == stream.Length, "drag source data");
            var image = data.Image;
            Require(!image.IsEmpty && image.IsSame(image) && image.Width > 0 && image.Height > 0, "drag image identity");
            byte[] preview = null;
            var scales = new HashSet<float>();
            foreach (float requested in new[] { 1f, 2f })
            {
                Require(image.GetRepresentationInfo(requested, out float scale, out int width, out int height) &&
                    scale > 0 && image.HasRepresentation(scale) && width > 0 && height > 0, "drag image scale");
                scales.Add(scale);
                var png = image.GetAsPNG(requested, true, out int w, out int h);
                preview ??= png;
                var jpeg = image.GetAsJPEG(requested, 85, out int jw, out int jh);
                var bitmap = image.GetAsBitmap(requested, ColorType.Bgra8888, AlphaType.PreMultiplied, out int bw, out int bh);
                Require(width == w && height == h && jw == w && jh == h && bw == w && bh == h &&
                    bitmap.Length == w * h * 4 && png[0] == 137 && png[1] == 80 && jpeg[0] == 255 && jpeg[1] == 216,
                    $"drag image export {requested}x ({scale}x)");
            }
            foreach (float scale in scales)
            {
                Require(image.RemoveRepresentation(scale) && !image.HasRepresentation(scale) &&
                    !image.RemoveRepresentation(scale), "drag image removal " + scale);
            }
            return preview;
        }

        public bool Start(IWebBrowser view, IDragData data, int x, int y)
        {
            try
            {
                if (consume == null) Inspect(data);
                else consume(data);
            }
            catch (Exception error)
            {
                completed.TrySetException(error);
                return false;
            }
            var host = view.GetBrowser().GetHost();
            Cef.UIThreadTaskFactory.StartNew(() =>
            {
                try
                {
                    host.DragSourceEndedAt(x, y, DragOperationsMask.None);
                    host.DragSourceSystemDragEnded();
                    completed.TrySetResult(true);
                }
                catch (Exception error) { completed.TrySetException(error); }
            });
            return true;
        }

        private sealed class Handler : DefaultRenderHandler
        {
            private readonly ChromiumWebBrowser owner;
            internal Handler(ChromiumWebBrowser view, Action<IDragData> consume = null) : base(view)
            {
                owner = view;
                Drag = new ImageDrag(consume);
            }

            internal readonly ImageDrag Drag;
            internal readonly RenderInput Input = new();

            public override bool GetScreenPoint(int x, int y, out int screenX, out int screenY)
            {
                screenX = x + 100;
                screenY = y + 100;
                Input.Point(x, y);
                return true;
            }
            public override void OnPopupSize(Rect rect) => Input.Size(rect);
            public override void OnPopupShow(bool show) => Input.Show(show);
            public override void OnCursorChange(IntPtr cursor, CursorType type, CursorInfo info)
            {
                if (type == CursorType.IBeam) { Input.TextCursor = true; }
            }
            public override void OnImeCompositionRangeChanged(CefSharp.Structs.Range selection, Rect[] bounds)
            {
                if (bounds.Length == 2 && bounds[0].Height > 0 && bounds[1].Width > 0 && selection.To - selection.From == 2)
                    Input.Composition = true;
            }
            public override void OnVirtualKeyboardRequested(IBrowser browser, TextInputMode mode)
            {
                if (mode == TextInputMode.Text && browser.Identifier == owner.BrowserCore.Identifier)
                    Input.Keyboard = true;
            }
            public override void UpdateDragCursor(DragOperationsMask operation) => Input.Cursor(operation);

            public override bool StartDragging(IDragData data, DragOperationsMask mask, int x, int y) =>
                Drag.Start(owner, data, x, y);
        }

        public static async Task TransferAsync(string url, Action<IDragData> consume)
        {
            using var view = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false, useLegacyRenderHandler: false);
            var handler = new Handler(view, consume);
            view.RenderHandler = handler;
            var loaded = view.WaitForInitialLoadAsync();
            view.CreateBrowser();
            Require((await loaded.WaitAsync(TimeSpan.FromSeconds(15))).Success, "image transfer navigation");
            await BrowserScenario.WaitForScriptContextAsync(view);
            await handler.Drag.VerifyAsync(view);
        }

        internal static async Task VerifyOffScreenAsync(string url, List<string> contracts)
        {
            using var view = new ChromiumWebBrowser(url + "?drag=1", automaticallyCreateBrowser: false, useLegacyRenderHandler: false);
            var handler = new Handler(view);
            view.RenderHandler = handler;
            var loaded = view.WaitForInitialLoadAsync();
            view.CreateBrowser();
            Require((await loaded.WaitAsync(TimeSpan.FromSeconds(15))).Success, "drag navigation");
            await VerifyDropAsync(view, handler.Input);
            await handler.Drag.VerifyAsync(view);
            await handler.Input.VerifyAsync(view, contracts);
            contracts.Add("drag.target");
            contracts.Add("drag.source");
        }

        public async Task VerifyAsync(IWebBrowser view)
        {
            var setup = await view.EvaluateScriptAsPromiseAsync(@"
                const canvas = document.createElement('canvas');
                canvas.width = 64; canvas.height = 48;
                const c = canvas.getContext('2d');
                c.fillStyle = '#a34e67'; c.fillRect(0, 0, 64, 48);
                window.dragImage = new Image();
                dragImage.style = 'position:fixed;left:0;top:0;z-index:10000';
                window.dragEnds=[];
                dragImage.ondragend = e => dragEnds.push(e.dataTransfer.dropEffect);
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
                for (int x = 20; x <= 90 && !completed.Task.IsCompleted; x += 10)
                {
                    await Task.Delay(40);
                    host.SendMouseMoveEvent(new MouseEvent(x, 20, CefEventFlags.LeftMouseButton), false);
                }
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var end = await view.EvaluateScriptAsPromiseAsync("""
                    for(let i=0;i<100 && !dragEnds.length;i++) await new Promise(r=>setTimeout(r,20));
                    return dragEnds.join(',');
                    """);
                Require(end.Result is "none", "cancelled drag end " + end.Result);
            }
            finally
            {
                host.SendMouseClickEvent(new MouseEvent(95, 20, CefEventFlags.None), MouseButtonType.Left, true, 1);
                await view.EvaluateScriptAsync("dragImage.remove()");
            }
        }

        public static async Task VerifyDropAsync(IWebBrowser browser, RenderInput input = null)
        {
            await BrowserScenario.WaitForScriptContextAsync(browser);
            var setup = await browser.EvaluateScriptAsync(@"(() => {
                window.dropEvents = [];
                const target = document.createElement('div');
                target.id = 'drop-target';
                target.style = 'position:fixed;inset:0;z-index:10000';
                for (const name of ['dragenter','dragover','dragleave','drop']) {
                    target.addEventListener(name, e => {
                        e.preventDefault();
                        dropEvents.push(name == 'drop' ? e.dataTransfer.getData('text/plain') : name);
                    });
                }
                document.body.append(target);
                return true;
            })()");
            Require(setup.Result is true, "install drop target");
            try
            {
                using var payload = DragData.Create();
                payload.FragmentText = "transfer";
                var host = browser.GetBrowser().GetHost();
                var point = new MouseEvent(30, 30, CefEventFlags.None);
                const CefSharp.Enums.DragOperationsMask copy = CefSharp.Enums.DragOperationsMask.Copy;
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    host.DragTargetDragEnter(payload, point, copy);
                    host.DragTargetDragOver(point, copy);
                    host.DragTargetDragLeave();
                });
                var left = await browser.EvaluateScriptAsPromiseAsync(@"
                    for (let i = 0; i < 100 && dropEvents.length < 3; i++) await new Promise(r => setTimeout(r, 20));
                    return dropEvents.join(',');");
                Require(Equals(left.Result, "dragenter,dragover,dragleave"), $"leave events {left.Result}");
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    input?.BeginDrop();
                    host.DragTargetDragEnter(payload, point, copy);
                    host.DragTargetDragOver(point, copy);
                });
                await browser.EvaluateScriptAsPromiseAsync(@"
                    for (let i = 0; i < 100 && dropEvents.length < 5; i++) await new Promise(r => setTimeout(r, 20));
                    return dropEvents.length;");
                // DOM dragover can precede the renderer's acceptance callback on the browser UI thread.
                if (input != null) await input.CopyAccepted.WaitAsync(TimeSpan.FromSeconds(5));
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    host.DragTargetDragDrop(point);
                });
                var observed = await browser.EvaluateScriptAsPromiseAsync(@"
                    for (let i = 0; i < 100 && !dropEvents.includes('transfer'); i++) await new Promise(r => setTimeout(r, 20));
                    return dropEvents.join(',');");
                Require(Equals(observed.Result, "dragenter,dragover,dragleave,dragenter,dragover,transfer"),
                    $"drop events {observed.Result}");
            }
            finally { await browser.EvaluateScriptAsync("document.getElementById('drop-target').remove()"); }
        }
    }
}
