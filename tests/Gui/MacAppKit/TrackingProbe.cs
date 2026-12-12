using Backend.Platform;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace BrowserLifecycle
{
    internal static class TrackingProbe
    {
        private const string AppKit = "Backend.AppKit";

        [DllImport(AppKit)]
        private static extern void RunEventTrackingMode();
        [DllImport(AppKit)]
        private static extern int ShowDragWindow();
        [DllImport(AppKit)]
        private static extern int ReadDragWindow(out double dx, out double dy, out double scale, out int pressed);
        [DllImport(AppKit)]
        private static extern void CloseDragWindow();

        internal static async Task<object> RunAsync(MacMessageLoop loop, OffScreenSession session, int browserId, bool interactive)
        {
            Task<T> OnMain<T>(Func<T> work)
            {
                var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                loop.Dispatch(() =>
                {
                    try { done.TrySetResult(work()); }
                    catch (Exception error) { done.TrySetException(error); }
                });
                return done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            if (!interactive)
            {
                int calls = await OnMain(() =>
                {
                    int start = loop.WorkCalls;
                    RunEventTrackingMode();
                    return loop.WorkCalls - start;
                });
                if (calls is <= 0 or >= 600) { throw new InvalidOperationException($"Tracking loop made {calls} CEF calls."); }
                return new { trackingCalls = calls, physicalDrag = false };
            }

            if (await OnMain(ShowDragWindow) == 0) { throw new InvalidOperationException("A logged-in AppKit desktop is required."); }
            try
            {
                var clock = Stopwatch.StartNew();
                int responses = 0;
                int? firstWork = null;
                while (clock.Elapsed < TimeSpan.FromSeconds(90))
                {
                    await Task.Delay(80);
                    var before = await OnMain(Sample);
                    if (!before.down || before.moves == 0)
                    {
                        responses = 0;
                        firstWork = null;
                        continue;
                    }
                    firstWork ??= before.work;
                    var result = await session.EvaluateAsync(browserId, "window.fixtureResult.count", TimeSpan.FromSeconds(3), false);
                    var after = await OnMain(Sample);
                    if (!result.Success || result.Result is not 42) { throw new InvalidOperationException("Script failed during drag."); }
                    if (!after.down) { continue; }
                    responses++;
                    int calls = after.work - firstWork.Value;
                    if (responses >= 3 && calls > 0 && after.moves >= 2 && Math.Abs(after.dx) + Math.Abs(after.dy) >= 24)
                    {
                        return new { physicalDrag = true, after.moves, after.dx, after.dy, after.scale, responses, calls };
                    }
                }
                throw new TimeoutException("No sustained title-bar drag with live CEF and JavaScript was observed.");
            }
            finally { await OnMain(() => { CloseDragWindow(); return true; }); }

            (int moves, double dx, double dy, double scale, bool down, int work) Sample()
            {
                int moves = ReadDragWindow(out double dx, out double dy, out double scale, out int pressed);
                return (moves, dx, dy, scale, pressed != 0, loop.WorkCalls);
            }
        }
    }
}
