using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using Backend.Platform;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.Windows.Threading;
#else
using System.Runtime.InteropServices;
#endif

namespace BrowserLifecycle
{
    internal static class Program
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        internal static bool Sandboxed => Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_SANDBOX") == "1";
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
#if CEF_MAC
                    case "tracking-loop":
                    case "desktop-drag":
                    case "automated-drag":
#endif
                    case "nested-loop":
                    case "sandboxed":
                    case "script-lifecycle":
                    case "unsandboxed":
                    case "stress":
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

            Task ExerciseAsync(Action<Action> dispatchToOwner, MacMessageLoop? macLoop = null) => mode is "repeated" or "stress" ?
                BrowserCycles.ExerciseAsync(dispatchToOwner, url, directory, mode == "stress", macLoop) : ExerciseBrowserAsync(dispatchToOwner, mode, url, directory, macLoop);
        }

        private static async Task ExerciseBrowserAsync(Action<Action> dispatchToOwner, string mode, string url, string directory,
            MacMessageLoop? macLoop)
        {
            bool customScheme = mode == "custom-scheme";
            if (customScheme) { url = SchemeFixture.Url; }
            var navigation = Completion<CefNavigation>();
            var renderer = Completion<RendererReady>();
            var rendererTerminated = Completion<int>();
            var currentRenderers = new ConcurrentDictionary<int, RendererReady>();
            var laterNavigations = new ConcurrentDictionary<string, TaskCompletionSource<CefNavigation>>();
            var timer = new Stopwatch();
            double firstPaintMs = 0;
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
                        if (!painted.Task.IsCompleted) { firstPaintMs = timer.Elapsed.TotalMilliseconds; }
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
                    // The old main frame may report an aborted load while CEF swaps in a replacement.
                    if (laterNavigations.TryGetValue(result.Url, out var completed) &&
                        result.StatusCode != (int)cef_errorcode_t.ERR_ABORTED && result.StatusCode != 0)
                    {
                        completed.TrySetResult(result);
                    }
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
                RendererTerminated = (browser, _, _, _) => rendererTerminated.TrySetResult(CefBrowser.Identifier(browser)),
                BrowserClosed = id =>
                {
                    closedId = id;
                    closeThread = CefThreads.ThreadId;
                    Interlocked.Increment(ref closes);
                }
            };

            string helperName = OperatingSystem.IsWindows() ? "Backend.Subprocess.exe" : "Backend.Subprocess";
            string? helper = mode == "same-entry" || macLoop != null ? null : Path.Combine(AppContext.BaseDirectory, helperName);
            var cef = BrowserSession.InitializeOffScreen(host, Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"),
                helper, info =>
                {
                    currentRenderers[info.BrowserId] = info;
                    renderer.TrySetResult(info);
                }, error => renderer.TrySetException(error),
                switches: WindowsTestBrowserSettings.BackendSwitches,
                noSandbox: macLoop != null ? mode == "unsandboxed" : !Sandboxed && mode != "sandboxed", macLoop: macLoop,
                schemes: customScheme ? SchemeFixture.Schemes : null);
            CefPaintFrame frame;
            int browserId;
            ulong uiThread;
            bool schemeRegistered = false;
            try
            {
                uiThread = await cef.Ready.WaitAsync(Timeout);
                Require((uiThread == ownerThread) == (macLoop != null), "CEF UI thread differs from the selected host loop.");
                if (customScheme)
                {
                    SchemeFixture.Register();
                    schemeRegistered = true;
                }
                var binding = mode == "script-lifecycle" ? new BindingFixture() : null;
                timer.Start();
                browserId = await cef.CreateOffScreenBrowserAsync(url, binding: binding).WaitAsync(Timeout);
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
                if (mode is "dedicated-helper" or "script-lifecycle")
                {
                    await CheckScriptEvaluationAsync(cef, browserId, directory);
                }
                if (mode == "script-lifecycle")
                {
                    ready = await CheckScriptLifetimeAsync(cef, ready, url, currentRenderers, laterNavigations,
                        rendererTerminated.Task, directory, binding!);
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
#if CEF_MAC
                if (mode is "tracking-loop" or "desktop-drag" or "automated-drag")
                {
                    messagePump = await TrackingProbe.RunAsync(macLoop!, cef, browserId, mode, directory);
                }
#endif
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
                    browserId, ownerThread, uiThread, firstPaintMs, processId = Environment.ProcessId, rendererPid = ready.ProcessId,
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
            int expectedCloses = mode == "script-lifecycle" ? 2 : 1;
            Require(closes == expectedCloses && closedId == browserId && closeThread == uiThread && shutdownThread == ownerThread,
                "Unexpected browser close or shutdown thread.");
            int pendingScripts = cef.PendingScriptCount;
            Require(finalRoots == initialRoots && pendingScripts == 0 && HasFixtureColors(frame),
                $"CEF callback roots ({initialRoots} to {finalRoots}) or copied pixels changed after shutdown.");
            WriteReport(directory, "closed.json", new { closedId, closes, closeThread, shutdownThread, initialRoots, finalRoots, pendingScripts });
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

        private static async Task CheckScriptEvaluationAsync(BrowserSession cef, int browserId, string directory)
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
            var promised = await cef.EvaluateAsync(browserId,
                "new Promise(resolve => setTimeout(() => resolve({entries:[null,42,'\\u6d4b\\u8bd5']}), 20))", Timeout, false);
            Require(promised.Success && promised.Result is System.Collections.Generic.IDictionary<string, object?> values &&
                values["entries"] is System.Collections.Generic.List<object?> promiseEntries &&
                promiseEntries.SequenceEqual(new object?[] { null, 42, "\u6d4b\u8bd5" }), "The Promise result lost its nested values.");
            var rejected = await cef.EvaluateAsync(browserId, "Promise.reject(new Error('fixture-rejected'))", Timeout, false);
            Require(!rejected.Success && rejected.Message == "Error: fixture-rejected", "The Promise rejection message changed.");
            var deferred = await cef.EvaluateAsync(browserId,
                "setTimeout(() => cefSharp.sendEvalScriptResponse(cefSharpInternalCallbackId, true, 17, false), 20); " +
                "return 'CefSharpDefEvalScriptRes';", Timeout, true);
            Require(deferred.Success && deferred.Result is 17, "The CefSharp Promise wrapper did not complete.");
            WriteReport(directory, "contracts.json", new
            {
                scenario = "javascript-round-trip",
                evaluation.Success, evaluation.Result, exception = error.Message,
                nestedTypes = typed.Success, cycleError = cycle.Message,
                promise = promised.Result, rejection = rejected.Message, deferred = deferred.Result
            });
        }

        private static async Task<RendererReady> CheckScriptLifetimeAsync(BrowserSession cef, RendererReady ready,
            string url, ConcurrentDictionary<int, RendererReady> currentRenderers,
            ConcurrentDictionary<string, TaskCompletionSource<CefNavigation>> laterNavigations,
            Task<int> rendererTerminated, string directory, BindingFixture binding)
        {
            int browserId = ready.BrowserId;
            var timed = cef.EvaluateAsync(browserId,
                "const until = performance.now() + 900; while (performance.now() < until) {} window.lateResult = 17;",
                TimeSpan.FromMilliseconds(300), false);
            await RequireCanceledAsync(timed, "Explicit timeout");
            var late = await cef.EvaluateAsync(browserId, "window.lateResult", Timeout, false);
            Require(late.Success && late.Result is 17 && timed.IsCanceled, "A late response altered a canceled task.");

            var endless = cef.EvaluateAsync(browserId, "new Promise(() => {});", TimeSpan.FromMilliseconds(300), false);
            await RequireCanceledAsync(endless, "Pending Promise timeout");
            Require(cef.PendingScriptCount == 0, "A timed-out Promise remained pending.");

            using var cancellation = new CancellationTokenSource();
            var canceled = cef.EvaluateAsync(browserId,
                "const cancelUntil = performance.now() + 600; while (performance.now() < cancelUntil) {} 1;",
                null, false, cancellation.Token);
            Require(cef.PendingScriptCount == 1, "Expected one registered request before cancellation.");
            cancellation.Cancel();
            await RequireCanceledAsync(canceled, "Caller cancellation");

            var sameDocument = await cef.EvaluateAsync(browserId,
                "history.pushState(null, '', '#same-document'); window.lateResult", Timeout, false);
            Require(sameDocument.Success && sameDocument.Result is 17, "Same-document navigation lost the live context.");
            var navigating = cef.EvaluateAsync(browserId, "new Promise(() => {});", null, false);
            await LoadAsync(browserId, "?navigation=new-document");
            await RequireCanceledAsync(navigating, "Pending Promise across navigation");
            var differentDocument = await cef.EvaluateWhenReadyAsync(browserId, "typeof window.lateResult",
                Timeout, false, Timeout, CancellationToken.None);
            Require(differentDocument.Success && differentDocument.Result is "undefined",
                $"Unexpected script state after cross-document navigation: {differentDocument.Result}. {differentDocument.Message}");

            string otherUrl = url + "?instance=second";
            var otherNavigation = RegisterNavigation(otherUrl);
            var otherBinding = new BindingFixture();
            int other = await cef.CreateOffScreenBrowserAsync(otherUrl, binding: otherBinding).WaitAsync(Timeout);
            await RequireNavigationAsync(otherNavigation);
            await GetRendererAsync(other);
            var firstTools = new CefDevToolsSession((_, _) => { });
            var secondTools = new CefDevToolsSession((_, _) => { });
            Task<string> InspectAsync(int id, string expression) =>
                cef.ExecuteDevToolsMethodAsync(id == browserId ? firstTools : secondTools, id, "Runtime.evaluate",
                    JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true }),
                    Timeout, CancellationToken.None);
            async Task CheckLocationAsync(int id, string search)
            {
                using var result = JsonDocument.Parse(await InspectAsync(id, "location.search"));
                Require(result.RootElement.GetProperty("result").GetProperty("value").GetString() == search,
                    "DevTools returned a location from the wrong document.");
            }
            var locations = Task.WhenAll(CheckLocationAsync(browserId, "?navigation=new-document"),
                CheckLocationAsync(other, "?instance=second"));
            var isolated = await Task.WhenAll(Enumerable.Range(0, 6).SelectMany(index => new[]
            {
                cef.EvaluateAsync(browserId, $"location.search + ':{index}'", Timeout, false),
                cef.EvaluateAsync(other, $"location.search + ':{index}'", Timeout, false)
            })).WaitAsync(Timeout);
            for (int i = 0; i < isolated.Length; i++)
            {
                string query = i % 2 == 0 ? "?navigation=new-document" : "?instance=second";
                Require(isolated[i].Success && Equals(isolated[i].Result, $"{query}:{i / 2}"),
                    "A concurrent script response crossed browser or request identities.");
            }
            await locations.WaitAsync(Timeout);
            var closingCommand = InspectAsync(other, "new Promise(() => {})");
            await CheckLocationAsync(other, "?instance=second");
            Require(!closingCommand.IsCompleted, "Expected a pending DevTools command before close.");
            using var closeCallback = await BindCallbackAsync(other, otherBinding);
            var closing = closeCallback.ExecuteAsync(null, new object?[] { "wait" });
            Require(cef.PendingScriptCount == 1, "Expected one pending script before closing the second browser.");
            var survivor = cef.EvaluateAsync(browserId, "new Promise(resolve => window.finishScript = resolve)", Timeout, false);
            var registered = await cef.EvaluateAsync(browserId, "typeof window.finishScript", Timeout, false);
            Require(registered.Success && registered.Result is "function" && cef.PendingScriptCount == 2,
                "Both browsers must have a pending script before close.");
            await cef.CloseBrowserAsync(other).WaitAsync(Timeout);
            await RequireCanceledAsync(closing, "Browser close");
            await RequireCanceledAsync(closingCommand, "DevTools browser close");
            await CheckLocationAsync(browserId, "?navigation=new-document");
            Require(!closeCallback.CanExecute, "The closed browser left a live JavaScript callback.");
            Require(!survivor.IsCompleted && cef.PendingScriptCount == 1, "Close canceled another browser's request.");
            var released = await cef.EvaluateAsync(browserId, "window.finishScript(42); true", Timeout, false);
            var completed = await survivor.WaitAsync(Timeout);
            Require(released.Success && completed.Success && completed.Result is 42, "The surviving browser lost its pending script.");
            Require(cef.PendingScriptCount == 0, "Browser close left a script request registered.");

            ready = await GetRendererAsync(browserId);
            using var renderer = Process.GetProcessById(ready.ProcessId);
            using var retiredCallback = await BindCallbackAsync(browserId, binding);
            var pending = cef.EvaluateAsync(browserId,
                "const until = performance.now() + 4000; while (performance.now() < until) {} 42;", null, false);
            await Task.Delay(150);
            Require(!pending.IsCompleted, "The crash fixture needs a pending script.");
            renderer.Kill();
            await renderer.WaitForExitAsync().WaitAsync(Timeout);
            Require(await rendererTerminated.WaitAsync(Timeout) == browserId, "CEF reported termination for a different browser.");
            await RequireCanceledAsync(pending, "Renderer termination");
            Require(cef.PendingScriptCount == 0, "Renderer termination left a script request registered.");
            Require(!retiredCallback.CanExecute, "The terminated renderer left a live JavaScript callback.");

            await LoadAsync(browserId, "?renderer=restarted");
            RendererReady replacement = await GetRendererAsync(browserId, ready.ProcessId);
            var evaluated = await cef.EvaluateWhenReadyAsync(browserId, "window.fixtureResult.count",
                Timeout, false, Timeout, CancellationToken.None);
            Require(evaluated.Success && evaluated.Result is 42, "The replacement renderer did not evaluate JavaScript.");
            await CheckLocationAsync(browserId, "?renderer=restarted");
            using var rebound = await BindCallbackAsync(browserId, binding);
            retiredCallback.Dispose();
            var reply = await rebound.ExecuteAsync(Timeout, new object?[] { "restarted" }).WaitAsync(Timeout);
            Require(reply.Success && reply.Result is "restarted", "The new renderer callback did not survive release of the old callback.");
            WriteReport(directory, "script-lifecycle.json", new
            {
                browserId, terminated = ready.ProcessId, replacement = replacement.ProcessId, concurrent = isolated.Length,
                timeoutCanceled = timed.IsCanceled, callerCanceled = canceled.IsCanceled, closeCanceled = closing.IsCanceled,
                terminationCanceled = pending.IsCanceled, promiseTimedOut = endless.IsCanceled,
                promiseNavigationCanceled = navigating.IsCanceled, returned = evaluated.Result, pending = cef.PendingScriptCount,
                devToolsCloseCanceled = closingCommand.IsCanceled, devToolsAfterRestart = true,
                callbackAfterRestart = reply.Result, callbackCanceledOnClose = closing.IsCanceled
            });
            return replacement;

            async Task<ScriptCallback> BindCallbackAsync(int id, BindingFixture fixture)
            {
                var result = await cef.EvaluateAsync(id, "(async () => { await cefSharp.bindObjectAsync('fixture'); " +
                    "return await fixture.remember(value => value === 'wait' ? new Promise(() => {}) : value); })()", Timeout, false);
                Require(result.Success && Equals(result.Result, id), $"JavaScript did not bind to browser {id}. {result.Message}");
                return fixture.Callback ?? throw new InvalidOperationException("The fixture callback was not registered.");
            }

            Task<CefNavigation> RegisterNavigation(string targetUrl)
            {
                var next = Completion<CefNavigation>();
                Require(laterNavigations.TryAdd(targetUrl, next), $"Already waiting for navigation to '{targetUrl}'.");
                return next.Task;
            }

            async Task LoadAsync(int id, string query)
            {
                string target = url + query;
                var next = RegisterNavigation(target);
                await cef.LoadAsync(id, target).WaitAsync(Timeout);
                await RequireNavigationAsync(next);
            }

            static async Task RequireNavigationAsync(Task<CefNavigation> next)
            {
                var loaded = await next.WaitAsync(Timeout);
                Require(loaded.Error == null && loaded.StatusCode == 200,
                    $"Navigation to '{loaded.Url}' failed. HTTP {loaded.StatusCode}. {loaded.Error}");
            }

            async Task<RendererReady> GetRendererAsync(int id, int previousPid = 0)
            {
                using var deadline = new CancellationTokenSource(Timeout);
                while (!currentRenderers.TryGetValue(id, out var rendererReady) || rendererReady.ProcessId == previousPid)
                {
                    await Task.Delay(20, deadline.Token);
                }
                return currentRenderers[id];
            }
        }

        internal static async Task RequireCanceledAsync(Task operation, string description)
        {
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(6));
            }
            catch (OperationCanceledException) when (operation.IsCanceled)
            {
                return;
            }
            throw new InvalidOperationException($"{description} did not cancel the pending script.");
        }

        private static void CheckMissingHelper(string directory)
        {
            string missing = Path.Combine(directory, "missing.exe");
            var host = new CefHostCallbacks(_ => { }, () => Array.Empty<int>(), Width, Height, null);
            try
            {
                BrowserSession.InitializeOffScreen(host, directory, Path.Combine(directory, "cef.log"), missing, _ => { }, _ => { },
                    switches: WindowsTestBrowserSettings.BackendSwitches);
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
            const int previousProtocol = 2;
            using var message = RendererReadyMessage.Create(previousProtocol, Environment.ProcessId, 1, "frame");
            try
            {
                message.Use(pointer => RendererReadyMessage.TryReadFromRenderer(0, 0, cef_process_id_t.PID_RENDERER, pointer, out _));
            }
            catch (InvalidOperationException error) when (error.Message.Contains($"Expected {RendererReadyMessage.Version}, got {previousProtocol}.", StringComparison.Ordinal))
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

        internal static void WriteReport(string directory, string name, object value)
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
