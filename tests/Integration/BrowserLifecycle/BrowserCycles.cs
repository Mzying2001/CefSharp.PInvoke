using Backend.Cef;
using Backend.Platform;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
            internal TaskCompletionSource<RendererReady> Renderer { get; } = Completion<RendererReady>();
            internal TaskCompletionSource<int> Navigation { get; } = Completion<int>();
            internal TaskCompletionSource<int> Paint { get; } = Completion<int>();
            internal TaskCompletionSource<int> Close { get; } = Completion<int>();
            internal TaskCompletionSource<(Task<byte[]> Capture, Task Close)> Race { get; } = Completion<(Task<byte[]>, Task)>();
        }

        internal static async Task ExerciseAsync(Action<Action> dispatchToOwner, string url, string directory, MacMessageLoop? macLoop = null)
        {
            int cycles = int.Parse(Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_CYCLES") ?? "3");
            Iteration? current = null;
            OffScreenSession? session = null;
            var delayedShutdown = Completion<Action>();
            ulong ownerThread = CefThreads.ThreadId;
            ulong shutdownThread = 0;
            int initialRoots = CefCallbackObject.LiveCount;
            int delayShutdown = 0;
            var samples = new List<object>();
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
                if (!frame.Popup && frame.Width == 320 && frame.Height == 240 && Program.HasFixtureColors(frame))
                {
                    Volatile.Read(ref current)?.Paint.TrySetResult(frame.BrowserId);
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
                        iteration.Navigation.TrySetResult(navigation.BrowserId);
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
                BrowserClosed = id => Volatile.Read(ref current)?.Close.TrySetResult(id)
            };
            string helperName = OperatingSystem.IsWindows() ? "Backend.Subprocess.exe" : "Backend.Subprocess";
            string? helper = macLoop == null ? Path.Combine(AppContext.BaseDirectory, helperName) : null;
            var cef = OffScreenSession.Initialize(callbacks, Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"),
                helper, info => Volatile.Read(ref current)?.Renderer.TrySetResult(info),
                error => Volatile.Read(ref current)?.Renderer.TrySetException(error), macLoop: macLoop);
            session = cef;
            string? screenshotRace = null;
            string? shutdownTimeout = null;
            try
            {
                ulong uiThread = await cef.UiReady.WaitAsync(Timeout);
                Require((uiThread == ownerThread) == (macLoop != null), "CEF UI thread differs from the selected host loop.");
                for (int number = 1; number <= cycles; number++)
                {
                    var timer = Stopwatch.StartNew();
                    var next = new Iteration($"{url}?cycle={number}", $"{url}?close={number}");
                    Volatile.Write(ref current, next);
                    int id = await cef.CreateOffScreenBrowserAsync(next.Url).WaitAsync(Timeout);
                    await Task.WhenAll(next.Navigation.Task, next.Renderer.Task, next.Paint.Task).WaitAsync(Timeout);
                    var renderer = await next.Renderer.Task;
                    Require(id == renderer.BrowserId && id == await next.Navigation.Task && id == await next.Paint.Task,
                        $"Unexpected browser callbacks for cycle {number}.");
                    if (number == 1)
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
                    if (number % 10 == 0)
                    {
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    }
                    samples.Add(new { number, browserId = id, renderer.ProcessId, milliseconds = timer.Elapsed.TotalMilliseconds });
                }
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
            Require(shutdownThread == ownerThread && initialRoots == finalRoots, "Shutdown changed the owner thread or callback root count.");
            File.WriteAllText(Path.Combine(directory, "cycles.json"), JsonSerializer.Serialize(new
            {
                samples, screenshotRace, shutdownTimeout, ownerThread, shutdownThread, initialRoots, finalRoots
            }));
        }

        private static TaskCompletionSource<T> Completion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void Require(bool condition, string message)
        {
            if (!condition) { throw new InvalidOperationException(message); }
        }
    }
}
