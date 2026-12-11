using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using Backend.Platform;
using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.Windows.Threading;
#else
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
#endif

namespace BrowserLifecycle
{
    internal static class Program
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        private const int Width = 320;
        private const int Height = 240;
        private const uint LeftColor = 0xffdb3412;
        private const uint RightColor = 0xff2468bc;

        [STAThread]
        private static int Main(string[] args)
        {
            Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
            Trace.AutoFlush = true;
            try
            {
                int childCode = CefProcess.ExecuteProcess();
                if (childCode != CefProcess.BrowserProcess)
                {
                    return childCode;
                }
                int separator = Array.IndexOf(args, "--");
                if (separator >= 0)
                {
                    args = args[(separator + 1)..];
                }
                if (args.Length != 3)
                {
                    throw new ArgumentException("Usage: BrowserLifecycle <mode> <fixture URL> <results directory>");
                }
                string mode = args[0];
                string directory = args[2];
                switch (mode)
                {
#if CEF_MAC
                    case "portable":
                        return PortableBrowserFixture.Run(args[1], directory);
#endif
#if !WINDOWS
                    case "utf8-argv":
                        CheckLinuxArguments();
                        return 0;
#endif
                    case "protocol-mismatch":
                        CheckProtocolMismatch();
                        return 0;
                    case "missing-helper":
                        CheckMissingHelper(directory);
                        return 0;
                    case "same-entry":
                    case "dedicated-helper":
                    case "custom-scheme":
                    case "scaled":
                    case "popup":
                    case "nested-loop":
                    case "sandboxed":
                    case "unsandboxed":
                    case "repeated":
                        return RunBrowser(mode, args[1], directory);
                    default:
                        throw new ArgumentException($"Unknown launch mode '{mode}'.");
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static int RunBrowser(string mode, string url, string directory)
        {
            if (OperatingSystem.IsMacOS())
            {
                MacMessageLoop.Run(loop => ExerciseAsync(loop.Dispatch, loop));
                return 0;
            }
#if WINDOWS
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            int exitCode = 1;
            _ = dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await ExerciseAsync(action => dispatcher.BeginInvoke(action));
                    exitCode = 0;
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                }
            });
            Dispatcher.Run();
            return exitCode;
#else
            using var dispatch = new BlockingCollection<Action>();
            Task run = ExerciseAsync(dispatch.Add);
            _ = run.ContinueWith(_ => dispatch.CompleteAdding(), TaskScheduler.Default);
            foreach (Action action in dispatch.GetConsumingEnumerable())
            {
                action();
            }
            run.GetAwaiter().GetResult();
            return 0;
#endif

            Task ExerciseAsync(Action<Action> dispatchToOwner, MacMessageLoop? macLoop = null) => mode == "repeated" ?
                BrowserCycles.ExerciseAsync(dispatchToOwner, url, directory, macLoop) : ExerciseBrowserAsync(dispatchToOwner, mode, url, directory, macLoop);
        }

        private static async Task ExerciseBrowserAsync(Action<Action> dispatchToOwner, string mode, string url, string directory,
            MacMessageLoop? macLoop)
        {
            bool customScheme = mode == "custom-scheme";
            if (customScheme) { url = SchemeFixture.Url; }
            var navigation = Completion<CefNavigation>();
            var renderer = Completion<RendererReady>();
            var painted = Completion<CefPaintFrame>();
            var popupShown = Completion<int>();
            var popupHidden = Completion<int>();
            var popupBounds = Completion<CefPopupChange>();
            var popupPixels = Completion<CefPaintFrame>();
            int closedId = 0;
            int closes = 0;
            ulong closeThread = 0;
            ulong ownerThread = CefThreads.ThreadId;
            ulong shutdownThread = 0;
            int initialRoots = CefCallbackObject.LiveCount;
            bool testPopup = mode == "popup";
            int scale = mode is "scaled" or "popup" ? 2 : 1;
            int pixelWidth = Width * scale;
            int pixelHeight = Height * scale;
            var host = new CefHostCallbacks(action => dispatchToOwner(() =>
            {
                shutdownThread = CefThreads.ThreadId;
                action();
            }), () => renderer.Task.IsCompletedSuccessfully ? new[] { renderer.Task.Result.ProcessId } : Array.Empty<int>(),
                Width, Height, frame =>
                {
                    if (!frame.Popup && frame.Width == pixelWidth && frame.Height == pixelHeight && HasFixtureColors(frame))
                    {
                        painted.TrySetResult(frame);
                    }
                    if (testPopup && frame.Popup)
                    {
                        popupPixels.TrySetResult(frame);
                    }
                })
            {
                ScaleFactor = scale,
                Popup = testPopup ? change =>
                {
                    if (change.Visible == true) { popupShown.TrySetResult(change.BrowserId); }
                    if (change.Visible == false) { popupHidden.TrySetResult(change.BrowserId); }
                    if (change.Bounds.HasValue) { popupBounds.TrySetResult(change); }
                } : null,
                Navigation = result =>
                {
                    if (result.Url == url)
                    {
                        if (result.Error != null || result.StatusCode != 200)
                        {
                            navigation.TrySetException(new InvalidOperationException($"Navigation failed for '{url}'. HTTP {result.StatusCode}. {result.Error}"));
                        }
                        else
                        {
                            navigation.TrySetResult(result);
                        }
                    }
                },
                BrowserClosed = id =>
                {
                    closedId = id;
                    closeThread = CefThreads.ThreadId;
                    Interlocked.Increment(ref closes);
                }
            };

            string helperName = OperatingSystem.IsWindows() ? "Backend.Subprocess.exe" : "Backend.Subprocess";
            string? helper = mode == "same-entry" || macLoop != null ? null : Path.Combine(AppContext.BaseDirectory, helperName);
            var cef = OffScreenSession.Initialize(host, Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"),
                helper, info => renderer.TrySetResult(info), error => renderer.TrySetException(error),
                noSandbox: macLoop != null ? mode == "unsandboxed" : mode != "sandboxed", macLoop: macLoop,
                schemes: customScheme ? SchemeFixture.Schemes : null);
            CefPaintFrame frame;
            int browserId;
            ulong uiThread;
            bool schemeRegistered = false;
            try
            {
                uiThread = await cef.UiReady.WaitAsync(Timeout);
                Require((uiThread == ownerThread) == (macLoop != null), "CEF UI thread differs from the selected host loop.");
                if (customScheme)
                {
                    SchemeFixture.Register();
                    schemeRegistered = true;
                }
                browserId = await cef.CreateOffScreenBrowserAsync(url).WaitAsync(Timeout);
                try
                {
                    await Task.WhenAll(navigation.Task, renderer.Task, painted.Task).WaitAsync(Timeout);
                }
                catch (TimeoutException error)
                {
                    throw new TimeoutException($"Browser {browserId}: navigation {navigation.Task.Status}, " +
                        $"renderer {renderer.Task.Status}, paint {painted.Task.Status}.", error);
                }

                frame = await painted.Task;
                CefNavigation loaded = await navigation.Task;
                RendererReady ready = await renderer.Task;
                Require(ready.BrowserId == browserId && loaded.BrowserId == browserId && frame.BrowserId == browserId &&
                    ready.FrameId == loaded.FrameId, "The renderer, navigation and paint must belong to the same browser and main frame.");
                Require(frame.DirtyRects.Length > 0 && frame.Stride == pixelWidth * 4 && frame.Pixels.Length == frame.Stride * pixelHeight,
                    "Unexpected paint buffer layout.");
                if (mode == "dedicated-helper")
                {
                    await CheckScriptEvaluationAsync(cef, browserId, directory);
                }
                byte[] screenshot = await cef.CaptureScreenshotAsync(browserId, "png").WaitAsync(Timeout);
                CheckPng(screenshot, pixelWidth, pixelHeight);
                File.WriteAllBytes(Path.Combine(directory, "screenshot.png"), screenshot);
                object? messagePump = null;
                if (mode == "nested-loop" && macLoop != null)
                {
                    var nested = Completion<int>();
                    var idle = Completion<int>();
                    dispatchToOwner(() =>
                    {
                        int before = macLoop.WorkCalls;
                        macLoop.RunNestedLoop(TimeSpan.FromMilliseconds(500));
                        nested.TrySetResult(macLoop.WorkCalls - before);
                    });
                    int nestedCalls = await nested.Task.WaitAsync(Timeout);
                    var process = Process.GetCurrentProcess();
                    using (process)
                    {
                        TimeSpan cpuStart = process.TotalProcessorTime;
                        dispatchToOwner(() => idle.TrySetResult(macLoop.WorkCalls));
                        int idleStart = await idle.Task.WaitAsync(Timeout);
                        await Task.Delay(500);
                        var idleEnd = Completion<int>();
                        dispatchToOwner(() => idleEnd.TrySetResult(macLoop.WorkCalls));
                        int idleCalls = await idleEnd.Task.WaitAsync(Timeout) - idleStart;
                        Require(nestedCalls > 0 && idleCalls is > 0 and < 500, "AppKit pump starved or spun during the modal and idle checks.");
                        messagePump = new { nestedCalls, idleCalls, idleCpuMilliseconds = (process.TotalProcessorTime - cpuStart).TotalMilliseconds };
                    }
                }
                object? popup = null;
                if (testPopup)
                {
                    await cef.ClickAsync(browserId, 45, 34).WaitAsync(Timeout);
                    await Task.WhenAll(popupShown.Task, popupBounds.Task, popupPixels.Task).WaitAsync(Timeout);
                    CefPopupChange geometry = await popupBounds.Task;
                    var bounds = geometry.Bounds.GetValueOrDefault();
                    CefPaintFrame pixels = await popupPixels.Task;
                    Require(await popupShown.Task == browserId && geometry.BrowserId == browserId && pixels.BrowserId == browserId &&
                        bounds.width > 0 && bounds.height > 0 && pixels.Width == bounds.width * scale && pixels.Height == bounds.height * scale &&
                        pixels.Stride == pixels.Width * 4 && pixels.Pixels.Length == pixels.Stride * pixels.Height && pixels.DirtyRects.Length > 0,
                        "Popup geometry or scaled BGRA buffer did not match the host view.");
                    await cef.ClickAsync(browserId, 300, 220).WaitAsync(Timeout);
                    Require(await popupHidden.Task.WaitAsync(Timeout) == browserId, "The popup did not hide after a click outside it.");
                    popup = new { x = bounds.x, y = bounds.y, dipWidth = bounds.width, dipHeight = bounds.height,
                        pixelWidth = pixels.Width, pixelHeight = pixels.Height, hidden = true };
                }

                WriteReport(directory, "ready.json", new
                {
                    browserId, ownerThread, uiThread, processId = Environment.ProcessId, rendererPid = ready.ProcessId,
                    ready.FrameId, loaded.Url, loaded.StatusCode, frame.Width, frame.Height, frame.Stride,
                    dirtyRectCount = frame.DirtyRects.Length, leftBgra = $"{Pixel(frame, pixelWidth / 4, pixelHeight / 2):x8}",
                    rightBgra = $"{Pixel(frame, pixelWidth * 3 / 4, pixelHeight / 2):x8}", screenshotBytes = screenshot.Length, popup, messagePump
                });
                // Keep the renderer alive while the verifier records the executable and process handles.
                await WaitForInspectionAsync(directory).WaitAsync(Timeout);
            }
            finally
            {
                try
                {
                    if (schemeRegistered) { SchemeFixture.Unregister(); }
                }
                finally { await Task.Run(() => cef.StopAsync(Timeout)); }
            }

            int finalRoots = CefCallbackObject.LiveCount;
            Require(closes == 1 && closedId == browserId && closeThread == uiThread && shutdownThread == ownerThread,
                "Unexpected browser close or shutdown thread.");
            Require(finalRoots == initialRoots && HasFixtureColors(frame),
                $"CEF callback roots ({initialRoots} to {finalRoots}) or copied pixels changed after shutdown.");
            WriteReport(directory, "closed.json", new { closedId, closes, closeThread, shutdownThread, initialRoots, finalRoots });
        }

        private static async Task WaitForInspectionAsync(string directory)
        {
            string inspected = Path.Combine(directory, "processes-inspected");
            using var timeLimit = new CancellationTokenSource(Timeout);
            while (!File.Exists(inspected))
            {
                await Task.Delay(25, timeLimit.Token);
            }
        }

        private static async Task CheckScriptEvaluationAsync(OffScreenSession cef, int browserId, string directory)
        {
            var evaluation = await cef.EvaluateAsync(browserId, "JSON.stringify(window.fixtureResult)", Timeout, false);
            Require(evaluation.Success && evaluation.Result is string json &&
                json == "{\"name\":\"CefSharp\",\"count\":42,\"ok\":true,\"entries\":[1,null,\"\u6d4b\u8bd5\"]}",
                "The renderer did not return the frozen JavaScript result.");
            var error = await cef.EvaluateAsync(browserId, "throw new Error('fixture-js-error')", Timeout, false);
            Require(!error.Success && error.Message == "Uncaught Error: fixture-js-error\n@ about:blank:1:0",
                "The renderer did not return the frozen JavaScript error.");

            var typed = await cef.EvaluateAsync(browserId,
                "return {entries:[null,undefined,true,42,4294967295,2.5,'\\u6d4b\\u8bd5'], __private: 1};", Timeout, true);
            Require(typed.Success && typed.Result is System.Dynamic.ExpandoObject obj &&
                ((System.Collections.Generic.IDictionary<string, object?>)obj).TryGetValue("entries", out var value) &&
                value is System.Collections.Generic.List<object?> entries && entries.Count == 7 &&
                entries[0] is null && entries[1] is null && entries[2] is true && entries[3] is 42 &&
                entries[4] is 4294967295d && entries[5] is 2.5d && entries[6] is "\u6d4b\u8bd5",
                "The renderer did not preserve the nested CefSharp result types.");
            var cycle = await cef.EvaluateAsync(browserId, "let cycle = {}; cycle.self = cycle; cycle;", Timeout, false);
            Require(!cycle.Success && cycle.Message == "Cycle found", "A cyclic object did not report its serialization error.");
            WriteReport(directory, "contracts.json", new
            {
                scenario = "javascript-round-trip",
                evaluation.Success, evaluation.Result, exception = error.Message,
                nestedTypes = typed.Success, cycleError = cycle.Message
            });
        }

        private static void CheckMissingHelper(string directory)
        {
            string missing = Path.Combine(directory, "missing.exe");
            var host = new CefHostCallbacks(_ => { }, () => Array.Empty<int>(), Width, Height, null);
            try
            {
                OffScreenSession.Initialize(host, directory, Path.Combine(directory, "cef.log"), missing, _ => { }, _ => { });
            }
            catch (FileNotFoundException error) when (error.FileName == missing)
            {
                Console.WriteLine(error.Message);
                return;
            }
            throw new InvalidOperationException("CEF accepted a missing helper apphost.");
        }

        private static void CheckProtocolMismatch()
        {
            CefRuntime.Load(CefProcess.InstallationRoot);
            using var message = RendererReadyMessage.Create(1, Environment.ProcessId, 1, "frame");
            try
            {
                message.Use(pointer => RendererReadyMessage.TryReadFromRenderer(0, 0, cef_process_id_t.PID_RENDERER, pointer, out _));
            }
            catch (InvalidOperationException error) when (error.Message.Contains("Expected 2, got 1.", StringComparison.Ordinal))
            {
                Console.WriteLine(error.Message);
                return;
            }
            throw new InvalidOperationException("CEF accepted an incompatible renderer handshake.");
        }

#if !WINDOWS
        private static void CheckLinuxArguments()
        {
            using var startup = new CefMainArgs();
            var native = startup.Arguments;
            Require(native.argc == 7 && Marshal.ReadIntPtr(native.argv, native.argc * IntPtr.Size) == 0,
                "The native argc or argv terminator differs.");
            string? Read(int index) => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(native.argv, index * IntPtr.Size));
            Require(Read(0) == Environment.ProcessPath && Read(1) == "--probe=中文 空格" && Read(2) == string.Empty && Read(3) == "--",
                "CEF's native argv did not preserve the executable and UTF-8 argument bytes.");
        }
#endif

        private static void WriteReport(string directory, string name, object value)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value));
            File.Move(path + ".tmp", path);
        }

        internal static bool HasFixtureColors(CefPaintFrame frame) =>
            Pixel(frame, frame.Width / 4, frame.Height / 2) == LeftColor && Pixel(frame, frame.Width * 3 / 4, frame.Height / 2) == RightColor;

        private static uint Pixel(CefPaintFrame frame, int x, int y) => BitConverter.ToUInt32(frame.Pixels, y * frame.Stride + x * 4);

        private static void CheckPng(byte[] bytes, int width, int height)
        {
            Require(bytes.Length >= 24 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) && BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)) == width &&
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)) == height, "Unexpected DevTools screenshot format or dimensions.");
        }

        private static TaskCompletionSource<T> Completion<T>() => new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
