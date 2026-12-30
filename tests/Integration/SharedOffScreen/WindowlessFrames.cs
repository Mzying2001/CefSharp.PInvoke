using CefSharp;
using CefSharp.Structs;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class WindowlessFrames
    {
        private volatile int width = 160;
        private int measured;
        private int painted;
        private int screens;

        public Rect Measure()
        {
            var current = width;
            if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { measured = current; }
            return new Rect(0, 0, current, 120);
        }

        public void Screen(ScreenInfo? info)
        {
            if (info?.DeviceScaleFactor == 1 && Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
                Interlocked.Increment(ref screens);
        }

        public void Paint(Rect dirty, IntPtr buffer, int w, int h)
        {
            if (w != width || measured != w || h != 120 || buffer == IntPtr.Zero ||
                dirty.X < 0 || dirty.Y < 0 || dirty.Width <= 0 || dirty.Height <= 0 ||
                dirty.X + dirty.Width > w || dirty.Y + dirty.Height > h ||
                !Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { return; }
            if ((Marshal.ReadInt32(buffer, (60 * w + w / 2) * 4) & 0xffffff) == 0x1583ae)
                Interlocked.Increment(ref painted);
        }

        public async Task VerifyAsync(IWebBrowser view, string prefix, List<string> contracts)
        {
            var host = view.GetBrowser().GetHost();
            async Task WaitAsync(Func<bool> done, string operation)
            {
                for (int i = 0; i < 200; i++)
                {
                    if (done()) { return; }
                    host.SendExternalBeginFrame();
                    await Task.Delay(25);
                }
                throw new TimeoutException($"{prefix} {operation}: {screens} screens, {measured}px, {painted} paints");
            }

            var before = Volatile.Read(ref screens);
            host.NotifyScreenInfoChanged();
            await WaitAsync(() => Volatile.Read(ref screens) > before, "screen notification");
            var script = await view.EvaluateScriptAsync(
                "requestAnimationFrame(() => document.body.innerHTML = '<div style=\"position:fixed;inset:0;background:#1583ae;z-index:99999\"></div>')");
            if (!script.Success) { throw new InvalidOperationException(script.Message); }
            await WaitAsync(() => Volatile.Read(ref painted) > 0, "external frame");
            contracts.Add(prefix + ".external");

            await Task.Delay(150);
            var count = Volatile.Read(ref painted);
            host.Invalidate(PaintElementType.View);
            await WaitAsync(() => Volatile.Read(ref painted) > count, "invalidation");
            contracts.Add(prefix + ".invalidate");

            async Task VisibilityAsync(bool hidden)
            {
                host.WasHidden(hidden);
                for (int i = 0; i < 100; i++)
                {
                    var state = await view.EvaluateScriptAsync("document.hidden");
                    if (state.Success && state.Result is bool value && value == hidden) { return; }
                    await Task.Delay(25);
                }
                throw new TimeoutException($"{prefix} document.hidden did not become {hidden}");
            }
            await VisibilityAsync(true);
            await Task.Delay(150);
            count = Volatile.Read(ref painted);
            host.Invalidate(PaintElementType.View);
            await Task.Delay(150);
            if (Volatile.Read(ref painted) != count) { throw new InvalidOperationException("Paint while hidden"); }
            await VisibilityAsync(false);
            await WaitAsync(() => Volatile.Read(ref painted) > count, "restored paint");
            contracts.Add(prefix + ".visibility");

            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                count = painted;
                width = 192;
                host.WasResized();
            });
            await WaitAsync(() => Volatile.Read(ref painted) > count, "resized pixels");
            contracts.Add(prefix + ".resize");
        }
    }
}
