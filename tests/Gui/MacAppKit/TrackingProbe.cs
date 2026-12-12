using Backend.Platform;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace BrowserLifecycle
{
    internal static class TrackingProbe
    {
        private const string AppKit = "Backend.AppKit";

        [DllImport(AppKit)]
        private static extern void RunEventTrackingMode();
        [DllImport(AppKit)]
        private static extern int ShowDragWindow(int automated);
        [DllImport(AppKit)]
        private static extern int PublishDragWindow([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
        [DllImport(AppKit)]
        private static extern int ReadDragWindow(out double dx, out double dy, out double scale, out int pressed, out double time);
        [DllImport(AppKit)]
        private static extern void CloseDragWindow();

        internal static async Task<object> RunAsync(MacMessageLoop loop, OffScreenSession session, int browserId, string mode, string directory)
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

            if (mode == "tracking-loop")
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

            if (await OnMain(() => ShowDragWindow(mode == "automated-drag" ? 1 : 0)) == 0) { throw new InvalidOperationException("A logged-in AppKit desktop is required."); }
            try
            {
                var clock = Stopwatch.StartNew();
                if (mode == "automated-drag")
                {
                    string window = Path.Combine(directory, "window.json");
                    while (true)
                    {
                        int state = await OnMain(() => PublishDragWindow(window));
                        if (state == 1) { break; }
                        if (state < 0 || clock.Elapsed.TotalSeconds > 10)
                        {
                            throw new InvalidOperationException("Failed to publish an active, visible AppKit window.");
                        }
                        await Task.Delay(50);
                    }
                    return await ObserveDragAsync(() => OnMain(Sample), session, browserId, directory);
                }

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

            SamplePoint Sample()
            {
                int moves = ReadDragWindow(out double dx, out double dy, out double scale, out int pressed, out double time);
                return new SamplePoint(moves, dx, dy, scale, pressed != 0, loop.WorkCalls, time);
            }
        }

        private sealed record SamplePoint(int moves, double dx, double dy, double scale, bool down, int work, double time);

        private static async Task<object> ObserveDragAsync(Func<Task<SamplePoint>> sample, OffScreenSession session,
            int browserId, string directory)
        {
            var clock = Stopwatch.StartNew();
            var events = new List<object>();
            var replies = new List<(SamplePoint Start, SamplePoint End)>();
            string driver = Path.Combine(directory, "automation.json");
            try
            {
                // Keep sampling until the driver has released the button and finished capturing the window.
                while (clock.Elapsed < TimeSpan.FromSeconds(45))
                {
                    await Task.Delay(50);
                    var before = await sample();
                    if (!before.down || before.moves == 0)
                    {
                        events.Add(new { before });
                        if (!before.down && File.Exists(driver))
                        {
                            // AppKit may observe mouse up slightly after Quartz posted it. Retain all raw
                            // samples but only count complete replies within both views of the press.
                            using var report = JsonDocument.Parse(File.ReadAllBytes(driver));
                            var inputs = report.RootElement.GetProperty("events");
                            double down = inputs[1].GetProperty("time").GetDouble();
                            double up = inputs[inputs.GetArrayLength() - 1].GetProperty("time").GetDouble();
                            replies.RemoveAll(pair => pair.Start.time < down || pair.End.time >= up);
                            int responses = replies.Count;
                            if (responses < 3) { throw new InvalidOperationException($"Only {responses} replies during drag."); }
                            var first = replies[0].Start;
                            var last = replies[responses - 1].End;
                            if (last.time - first.time < 1.5 || last.moves < 2 ||
                                Math.Abs(last.dx) + Math.Abs(last.dy) < 24 || last.work <= first.work)
                            {
                                throw new InvalidOperationException($"Insufficient movement or CEF activity from {first} to {last}.");
                            }
                            return new
                            {
                                automatedDrag = true, physicalDrag = false, released = true,
                                last.moves, last.dx, last.dy, last.scale, responses,
                                calls = last.work - first.work, duration = last.time - first.time
                            };
                        }
                        continue;
                    }
                    var result = await session.EvaluateAsync(browserId, "window.fixtureResult.count", TimeSpan.FromSeconds(3), false);
                    var after = await sample();
                    events.Add(new { before, after, value = result.Result });
                    if (!result.Success || result.Result is not 42) { throw new InvalidOperationException("Script failed during drag."); }
                    if (after.down) { replies.Add((before, after)); }
                }
                throw new TimeoutException("The drag driver did not finish or release the mouse.");
            }
            finally { Program.WriteReport(directory, "events.json", events); }
        }
    }
}
