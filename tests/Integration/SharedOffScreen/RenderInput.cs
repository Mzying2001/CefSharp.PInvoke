using CefSharp;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Range = CefSharp.Structs.Range;

namespace SharedOffScreen
{
    public sealed class RenderInput
    {
        private volatile bool point, bounds, opened, closed;
        internal volatile bool TextCursor, Keyboard, Composition;
        private TaskCompletionSource<bool> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task CopyAccepted => accepted.Task;
        internal void BeginDrop() => accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Cursor(DragOperationsMask operation)
        {
            if (operation.HasFlag(DragOperationsMask.Copy) && Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { accepted.TrySetResult(true); }
        }

        public void Point(int x, int y)
        {
            if (x >= 0 && y >= 0 && Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { point = true; }
        }

        public void Size(Rect rect)
        {
            if (rect.Width > 0 && rect.Height > 0 && Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { bounds = true; }
        }

        public void Show(bool visible)
        {
            if (!Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { return; }
            if (visible) { opened = true; }
            else if (opened) { closed = true; }
        }

        public async Task VerifyAsync(IWebBrowser view, List<string> results)
        {
            var host = view.GetBrowser().GetHost();
            host.SetFocus(true);
            var setup = await view.EvaluateScriptAsPromiseAsync("""
                document.body.innerHTML = '<input inputmode=text style="position:fixed;left:0;top:0;width:100px;height:35px"><select style="position:fixed;left:0;top:55px;width:110px;height:30px"><option>A</option><option>B</option></select>';
                await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                return document.elementFromPoint(25,65).tagName;
                """);
            if (setup.Result is not "SELECT") { throw new InvalidOperationException("Select hit test"); }
            if (view is CefSharp.OffScreen.ChromiumWebBrowser)
            {
                var focus = await view.EvaluateScriptAsync("""
                    window.renderField = document.querySelector('input');
                    renderField.focus();
                    document.activeElement === renderField
                    """);
                if (focus.Result is not true) { throw new InvalidOperationException("OffScreen editor focus"); }
                host.SendMouseMoveEvent(new MouseEvent(25, 15, CefEventFlags.None), false);
                var touch = new TouchEvent { Id = 1, X = 25, Y = 15, Pressure = 1, RadiusX = 2, RadiusY = 2,
                    PointerType = PointerType.Touch, Type = TouchEventType.Pressed };
                host.SendTouchEvent(touch);
                await Task.Delay(80);
                touch.Type = TouchEventType.Released;
                host.SendTouchEvent(touch);
                for (int i = 0; i < 40 && !Keyboard; i++) { await Task.Delay(25); }
                host.ImeSetComposition("ni", new[] { new CompositionUnderline(new Range(0, 2), 0xff122334, 0, true) },
                    new Range(-1, -1), new Range(2, 2));
                for (int i = 0; i < 60 && !Composition; i++) { await Task.Delay(25); }
                var text = await view.EvaluateScriptAsync("renderField.value");
                if (text.Result is not "ni") { throw new InvalidOperationException("OffScreen composition: " + text.Result); }
                host.ImeCancelComposition();
            }
            var mouse = new MouseEvent(25, 65, CefEventFlags.None);
            host.SendMouseMoveEvent(mouse, false);
            host.SendMouseClickEvent(mouse, MouseButtonType.Left, false, 1);
            host.SendMouseClickEvent(mouse, MouseButtonType.Left, true, 1);
            for (int i = 0; i < 80 && !(opened && bounds); i++) { await Task.Delay(25); }
            if (OperatingSystem.IsMacOS())
            {
                // CEF only specifies NotifyMoveOrResizeStarted on Windows and Linux.
                var outside = new MouseEvent(140, 15, CefEventFlags.None);
                host.SendMouseClickEvent(outside, MouseButtonType.Left, false, 1);
                host.SendMouseClickEvent(outside, MouseButtonType.Left, true, 1);
            }
            else { host.NotifyMoveOrResizeStarted(); }
            for (int i = 0; i < 80 && !closed; i++) { await Task.Delay(25); }
            bool copy = CopyAccepted.IsCompletedSuccessfully;
            if (!(point && opened && bounds && closed && copy) ||
                view is CefSharp.OffScreen.ChromiumWebBrowser && !(TextCursor && Keyboard && Composition))
                throw new InvalidOperationException($"Point={point}, popup={opened}/{bounds}/{closed}, cursor={TextCursor}, keyboard={Keyboard}, composition={Composition}, copy={copy}");
            results.Add("render.popup");
            if (view is CefSharp.OffScreen.ChromiumWebBrowser) { results.Add("render.input"); }
        }
    }
}
