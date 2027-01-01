using Backend.Cef;
using Backend.Platform;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BrowserLifecycle
{
    internal static class BrowserCycles
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        private sealed record Iteration(string Url, string ClosingUrl)
        {
            internal Stopwatch Timer { get; } = Stopwatch.StartNew();
            internal int PaintCount;
            internal int Width, Height;
            internal double FirstPaintMs { get; set; }
            internal double NavigationMs { get; set; }
            internal TaskCompletionSource<int> Reload { get; } = Completion<int>();
            internal TaskCompletionSource<RendererReady> Renderer { get; } = Completion<RendererReady>();
            internal TaskCompletionSource<int> Navigation { get; } = Completion<int>();
            internal TaskCompletionSource<int> Paint { get; } = Completion<int>();
            internal TaskCompletionSource<int> Close { get; } = Completion<int>();
            internal TaskCompletionSource<(Task<byte[]> Capture, Task Close)> Race { get; } = Completion<(Task<byte[]>, Task)>();
        }

        internal static async Task ExerciseAsync(Action<Action> dispatchToOwner, string url, string directory, bool stress, MacMessageLoop? macLoop = null)
        {
            int cycles = int.Parse(Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_CYCLES") ?? "3");
            Iteration? current = null;
            BrowserSession? session = null;
            var delayedShutdown = Completion<Action>();
            ulong ownerThread = CefThreads.ThreadId;
            ulong shutdownThread = 0;
            int initialRoots = CefCallbackObject.LiveCount;
            int delayShutdown = 0;
            var samples = new List<object>();
            using var process = Process.GetCurrentProcess();
            using var journal = new StreamWriter(Path.Combine(directory, "samples.jsonl")) { AutoFlush = true };
            var elapsed = new Stopwatch();
            int completed = 0;
            int open = 0;
            int terminations = 0;
            var callbacks = new CefHostCallbacks(action =>
            {
                void ShutdownOnOwner()
                {
                    shutdownThread = CefThreads.ThreadId;
                    action();
                }
                if (Volatile.Read(ref delayShutdown) != 0)
                {
                    delayedShutdown.TrySetResult(ShutdownOnOwner);
                }
                else
                {
                    dispatchToOwner(ShutdownOnOwner);
                }
            }, () => Array.Empty<int>(), 320, 240, frame =>
            {
                var active = Volatile.Read(ref current);
                if (active != null && !frame.Popup)
                {
                    active.Width = frame.Width;
                    active.Height = frame.Height;
                    Interlocked.Increment(ref active.PaintCount);
                }
                if (!frame.Popup && frame.Width == 320 && frame.Height == 240 && Program.HasFixtureColors(frame))
                {
                    var iteration = active;
                    if (iteration != null && !iteration.Paint.Task.IsCompleted)
                    {
                        iteration.FirstPaintMs = iteration.Timer.Elapsed.TotalMilliseconds;
                        iteration.Paint.TrySetResult(frame.BrowserId);
                    }
                }
            })
            {
                ScaleFactor = 1,
                Navigation = navigation =>
                {
                    var iteration = Volatile.Read(ref current);
                    if (iteration == null) { return; }
                    if (navigation.Url == iteration.Url && navigation.StatusCode == 200)
                    {
                        iteration.NavigationMs = iteration.Timer.Elapsed.TotalMilliseconds;
                        iteration.Navigation.TrySetResult(navigation.BrowserId);
                    }
                    if (navigation.Url == iteration.Url + "&reload" && navigation.StatusCode == 200)
                    {
                        iteration.Reload.TrySetResult(navigation.BrowserId);
                    }
                    if (navigation.Url == iteration.ClosingUrl && navigation.StatusCode == 200)
                    {
                        using var cancellation = new CancellationTokenSource();
                        var capture = session!.CaptureScreenshotAsync(navigation.BrowserId, "png", cancellationToken: cancellation.Token);
                        var close = session.CloseBrowserAsync(navigation.BrowserId);
                        cancellation.Cancel();
                        iteration.Race.TrySetResult((capture, close));
                    }
                },
                RendererTerminated = (_, _, _, _) => Interlocked.Increment(ref terminations),
                BrowserOpened = _ => Interlocked.Increment(ref open),
                BrowserClosed = id =>
                {
                    Interlocked.Decrement(ref open);
                    Volatile.Read(ref current)?.Close.TrySetResult(id);
                }
            };
            string helperName = OperatingSystem.IsWindows() ? "Backend.Subprocess.exe" : "Backend.Subprocess";
            string? helper = macLoop == null ? Path.Combine(AppContext.BaseDirectory, helperName) : null;
            var cef = BrowserSession.InitializeOffScreen(callbacks, Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"),
                helper, info => Volatile.Read(ref current)?.Renderer.TrySetResult(info),
                error => Volatile.Read(ref current)?.Renderer.TrySetException(error),
                switches: WindowsTestBrowserSettings.BackendSwitches,
                noSandbox: Program.Sandboxed ? false : null, macLoop: macLoop);
            session = cef;
            // Each renderer retains a 1.5 MiB RendererMetrics mapping in the WOW64 host.
            // Bound churn for the ten-minute run while retaining the default compositor.
            int minimumCycleMs = stress && OperatingSystem.IsWindows() && IntPtr.Size == 4 ? 400 : 0;
            string? screenshotRace = null;
            string? shutdownTimeout = null;
            try
            {
                ulong uiThread = await cef.Ready.WaitAsync(Timeout);
                Require((uiThread == ownerThread) == (macLoop != null), "CEF UI thread differs from the selected host loop.");
                elapsed.Start();
                while (stress ? elapsed.Elapsed < TimeSpan.FromMinutes(10) : completed < cycles)
                {
                    int number = completed + 1;
                    var next = new Iteration($"{url}?cycle={number}", $"{url}?close={number}");
                    Volatile.Write(ref current, next);
                    int id = await cef.CreateOffScreenBrowserAsync(next.Url).WaitAsync(Timeout);
                    try
                    {
                        await Task.WhenAll(next.Navigation.Task, next.Renderer.Task, next.Paint.Task).WaitAsync(Timeout);
                    }
                    catch (TimeoutException error)
                    {
                        throw new TimeoutException($"Cycle {number}: navigation={next.Navigation.Task.Status}, " +
                            $"renderer={next.Renderer.Task.Status}, paint={next.Paint.Task.Status}, " +
                            $"frames={next.PaintCount}, last size={next.Width}x{next.Height}.", error);
                    }
                    var renderer = await next.Renderer.Task;
                    Require(id == renderer.BrowserId && id == await next.Navigation.Task && id == await next.Paint.Task,
                        $"Unexpected browser callbacks for cycle {number}.");
                    bool captureRace = stress ? number % 2 == 1 : number == 1;
                    Task? closingPromise = null;
                    if (stress)
                    {
                        await ExerciseScriptsAsync(cef, id, next);
                        while (next.Timer.ElapsedMilliseconds < minimumCycleMs)
                        {
                            await Task.Delay(Math.Max(1, minimumCycleMs - (int)next.Timer.ElapsedMilliseconds));
                        }
                        if (!captureRace)
                        {
                            closingPromise = cef.EvaluateAsync(id, "new Promise(() => {})", null, false);
                            Require(cef.PendingScriptCount == 1, "Missing pending script before close.");
                        }
                    }
                    if (captureRace)
                    {
                        await cef.LoadAsync(id, next.ClosingUrl).WaitAsync(Timeout);
                        var race = await next.Race.Task.WaitAsync(Timeout);
                        await race.Close.WaitAsync(Timeout);
                        try
                        {
                            await race.Capture.WaitAsync(Timeout);
                            screenshotRace = "captured-before-close";
                        }
                        catch (OperationCanceledException)
                        {
                            screenshotRace = "canceled";
                        }
                    }
                    else
                    {
                        await Task.Run(() => cef.CloseBrowserAsync(id)).WaitAsync(Timeout);
                    }
                    Require(await next.Close.Task.WaitAsync(Timeout) == id, $"Browser {id} did not close.");
                    if (closingPromise != null) { await Program.RequireCanceledAsync(closingPromise, "Browser close"); }
                    Require(open == 0 && cef.PendingScriptCount == 0 && terminations == 0,
                        $"Cycle {number} left an open browser, pending script or unexpected renderer termination.");
                    if (number % 10 == 0)
                    {
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    }
                    process.Refresh();
                    var sample = new
                    {
                        number, browserId = id, renderer.ProcessId, milliseconds = next.Timer.Elapsed.TotalMilliseconds,
                        firstPaintMs = next.FirstPaintMs, navigationMs = next.NavigationMs, elapsedMs = elapsed.Elapsed.TotalMilliseconds,
                        rssBytes = process.WorkingSet64, virtualBytes = process.VirtualMemorySize64, cpuMs = process.TotalProcessorTime.TotalMilliseconds,
                        allocatedBytes = GC.GetTotalAllocatedBytes(true), heapBytes = GC.GetTotalMemory(false),
                        roots = CefCallbackObject.LiveCount, pendingScripts = cef.PendingScriptCount, openBrowsers = open,
                        scripts = stress ? BurstSize * 2 : 0, navigationCanceled = stress,
                        closeRace = captureRace ? screenshotRace : closingPromise != null ? "promise-canceled" : "closed"
                    };
                    journal.WriteLine(JsonSerializer.Serialize(sample));
                    if (!stress) { samples.Add(sample); }
                    completed++;
                }
                elapsed.Stop();
                Volatile.Write(ref delayShutdown, 1);
                try
                {
                    await cef.StopAsync(TimeSpan.FromMilliseconds(10));
                    throw new InvalidOperationException("Shutdown did not honor its wait timeout.");
                }
                catch (TimeoutException error)
                {
                    shutdownTimeout = error.Message;
                    dispatchToOwner(await delayedShutdown.Task.WaitAsync(Timeout));
                }
            }
            finally
            {
                Volatile.Write(ref delayShutdown, 0);
                await cef.StopAsync(Timeout);
            }
            int finalRoots = CefCallbackObject.LiveCount;
            Require(shutdownThread == ownerThread && initialRoots == finalRoots && terminations == 0 && open == 0 && cef.PendingScriptCount == 0, "Shutdown changed the owner thread or callback root count.");
            File.WriteAllText(Path.Combine(directory, "cycles.json"), JsonSerializer.Serialize(new
            {
                minimumCycleMs,
                samples, completed, durationMs = elapsed.Elapsed.TotalMilliseconds, screenshotRace,
                shutdownTimeout, ownerThread, shutdownThread, initialRoots, finalRoots, terminations
            }));
        }

        private const int BurstSize = 8;

        private static async Task ExerciseScriptsAsync(BrowserSession cef, int id, Iteration iteration)
        {
            await BurstAsync(iteration.Url);
            var pending = cef.EvaluateAsync(id, "new Promise(() => {})", null, false);
            Require(cef.PendingScriptCount == 1, "Missing pending script before navigation.");
            string reload = iteration.Url + "&reload";
            await cef.LoadAsync(id, reload).WaitAsync(Timeout);
            Require(await iteration.Reload.Task.WaitAsync(Timeout) == id, "Cross-document callback mismatch.");
            await Program.RequireCanceledAsync(pending, "Navigation");
            await BurstAsync(reload);

            async Task BurstAsync(string url)
            {
                var tasks = Enumerable.Range(0, BurstSize).Select(index =>
                    cef.EvaluateWhenReadyAsync(id, $"Promise.resolve(location.href + ':{index}')", Timeout,
                        false, Timeout, CancellationToken.None));
                var results = await Task.WhenAll(tasks).WaitAsync(Timeout);
                for (int index = 0; index < results.Length; index++)
                {
                    var result = results[index];
                    Require(result.Success && Equals(result.Result, $"{url}:{index}"),
                        $"Unexpected JS response for {url}:{index} ({result.Message}, {result.Result}).");
                }
            }
        }

        private static TaskCompletionSource<T> Completion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void Require(bool condition, string message)
        {
            if (!condition) { throw new InvalidOperationException(message); }
        }
    }
}
