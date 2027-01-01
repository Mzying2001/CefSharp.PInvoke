using CefSharp;
using CefSharp.Callback;
using CefSharp.DevTools;
using CefSharp.Handler;
using CefSharp.Wpf;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Bitmap = System.Drawing.Bitmap;
using OffScreenBrowser = CefSharp.OffScreen.ChromiumWebBrowser;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private sealed class FocusProbe : IRenderProcessMessageHandler
        {
            internal readonly TaskCompletionSource<bool> Seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<JavascriptException> Error = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void OnContextCreated(IWebBrowser control, IBrowser browser, IFrame frame) { }
            public void OnContextReleased(IWebBrowser control, IBrowser browser, IFrame frame) { }
            public void OnUncaughtException(IWebBrowser control, IBrowser browser, IFrame frame, JavascriptException exception)
            {
                if (frame.IsMain && exception.Message.Contains("fixture-uncaught") && Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
                {
                    Error.TrySetResult(exception);
                }
            }
            public void OnFocusedNodeChanged(IWebBrowser control, IBrowser browser, IFrame frame, IDomNode node)
            {
                if (node?["id"] == "focus-probe")
                {
                    Seen.TrySetResult(frame.IsMain && node.TagName == "INPUT" &&
                        node.AttributeNames.Contains("id") && node.HasAttribute("id") && !node.HasAttribute("missing"));
                }
            }
        }

        private const int Left = 0xDB3412;
        private const int Right = 0x2468BC;

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Any(arg => arg.StartsWith("--type=", StringComparison.Ordinal)))
                return RunRenderer(args);
            if (args[0] == "loop") { return RunLoop(args); }
            if (args[0] == "relaunch") { return RunSecondInstance(args); }
            string url = args[0];
            string output = args[1];
            int exit = 1;
            bool interactive = Array.IndexOf(args, "interactive") >= 0;
            using var trace = new TextWriterTraceListener(Path.Combine(output, "runtime.log"));
            Trace.Listeners.Add(trace);
            Trace.AutoFlush = true;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var report = new Dictionary<string, object> { ["ownerThread"] = GetCurrentThreadId() };
            var handler = new RelaunchHandler();
            var window = new Window { Width = 530, Height = 300, Title = "CefSharp Windows controls" };
            window.Loaded += async (_, _) =>
            {
                try
                {
                    await VerifyAsync(window, url, output, report, args.Length > 2 && args[2] == "official-javascript", interactive, handler, args.Last());
                    exit = 0;
                }
                catch (Exception error)
                {
                    report["error"] = error.ToString();
                }
                finally
                {
                    if (Cef.IsInitialized == true)
                    {
                        try
                        {
                            window.Close();
                            await app.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            Trace.TraceInformation("Waiting for browser disposal on the initialization STA.");
                            if (args.Last() is not ("--cookie-write" or "--cookie-read"))
                                Cef.WaitForBrowsersToClose(10000);
                            Trace.TraceInformation("Starting CEF shutdown.");
                            Cef.Shutdown();
                            Require(handler.IsDisposed, "Release the browser process handler at shutdown");
                            report["shutdownThread"] = GetCurrentThreadId();
                            report["isShutdown"] = Cef.IsShutdown;
                        }
                        catch (Exception error)
                        {
                            report["shutdownError"] = error.ToString();
                            exit = 1;
                        }
                    }
                    report["exitCode"] = exit;
                    File.WriteAllText(Path.Combine(output, "browser.json"), JsonSerializer.Serialize(report));
                    app.Shutdown(exit);
                }
            };
            return app.Run(window);
        }

        private static async Task VerifyAsync(Window window, string url, string output, IDictionary<string, object> report,
            bool officialJavascript, bool interactive, RelaunchHandler handler, string mode)
        {
            CefSharpSettings.FocusedNodeChangedEnabled = true;
            CefSharpSettings.ConcurrentTaskExecution = true;
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using (var settings = new CefSettings
            {
                RootCachePath = Path.Combine(output, "profile"),
                LogFile = Path.Combine(output, "cef.log")
            })
            {
                if (mode == "--renderer-probe") settings.BrowserSubprocessPath = Environment.ProcessPath;
                else if (officialJavascript)
                {
                    settings.BrowserSubprocessPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CefSharp.BrowserSubprocess.exe");
                }
                WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
                SharedOffScreen.BrowserScenario.ConfigureGlobals(settings);
                Require(Cef.Initialize(settings, true, handler), "Cef.Initialize");
                if (mode == "--renderer-probe")
                {
                    await VerifyRendererAsync(window, url, report);
                    return;
                }
                if (!officialJavascript)
                {
                    bool duplicateRejected = false;
                    using var secondSettings = new CefSettings();
                    try { Cef.Initialize(secondSettings); }
                    catch (InvalidOperationException) { duplicateRejected = true; }
                    Require(duplicateRejected && Cef.IsInitialized == true, "Reject repeated initialization without losing the session");
                }
                Require(Cef.GetExitCode() == CefSharp.Enums.ResultCode.NormalExit, "Successful initialization exit code");
            }

            if (mode is "--cookie-write" or "--cookie-read")
            {
                await CookieFixture.VerifyRestartAsync(Path.Combine(output, "profile", "cookies"), mode == "--cookie-write");
                return;
            }

            var childLoaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var painted = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var contextHandler = new ResourceFixture.ContextHandler();
            using var firstContext = new RequestContext(contextHandler);
            using var secondContext = new RequestContext(new RequestContextSettings());
            using var sharedContext = new RequestContext(firstContext);
            await CookieFixture.SeedAsync(url, firstContext, "first");
            await CookieFixture.SeedAsync(url, secondContext, "second");
            await ResourceFixture.RegisterAsync(url, firstContext, contextHandler);
            var requests = new RequestFixture(() => Cef.CurrentlyOnThread(CefThreadIds.TID_IO));
            var accessibility = new SharedOffScreen.ObjectContracts.Values();
            var focus = new FocusProbe();
            using var audio = new AudioProbe();
            using var browser = new InputBrowser(url)
            {
                Width = 320, Height = 240, RequestContext = firstContext, RequestHandler = requests,
                ResourceRequestHandlerFactory = new ResourceFixture.Factory(),
                RenderProcessMessageHandler = focus,
                AudioHandler = audio,
                AccessibilityHandler = accessibility
            };
            using var other = new ChromiumWebBrowser(url + "?second=1")
            {
                Width = 160, Height = 120, RequestContext = secondContext, RequestHandler = requests
            };
            var binding = new JavascriptBindingFixture("first");
            binding.Configure(browser.JavascriptObjectRepository);
            var otherBinding = new JavascriptBindingFixture("second");
            otherBinding.Configure(other.JavascriptObjectRepository, "FixtureBridge");
            browser.Paint += (_, frame) =>
            {
                if (!frame.IsPopup && frame.Width >= 320 && frame.Height >= 240 &&
                    Pixel(frame.Buffer, frame.Width, frame.Width / 4, frame.Height / 2) == Left &&
                    Pixel(frame.Buffer, frame.Width, frame.Width * 3 / 4, frame.Height / 2) == Right)
                {
                    painted.TrySetResult(GetCurrentThreadId());
                }
            };
            browser.FrameLoadEnd += (_, frame) =>
            {
                if (!frame.Frame.IsMain && frame.Frame.Name == "script-frame")
                {
                    childLoaded.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
                }
                if (frame.Frame.IsMain && frame.Url == url) { loaded.TrySetResult(frame.HttpStatusCode); }
            };
            var views = new StackPanel { Orientation = Orientation.Horizontal };
            views.Children.Add(browser);
            views.Children.Add(other);
            window.Content = views;
            await Within(Task.WhenAll(painted.Task, loaded.Task), "official WPF navigation and OnPaint");
            Require(await loaded.Task == 200 && browser.IsBrowserInitialized, "navigation status and browser initialization");
            report["cefUiThread"] = await painted.Task;
            report["wpfSettings"] = await SharedOffScreen.SettingsProbe.VerifyAsync(url, async (address, context, options, inspect) =>
            {
                using var view = new ChromiumWebBrowser(address) { RequestContext = context, BrowserSettings = options };
                var ready = view.WaitForInitialLoadAsync();
                var popup = new Window { Width = 320, Height = 240, Content = view, Owner = window };
                popup.Show();
                try
                {
                    Require((await ready.WaitAsync(TimeSpan.FromSeconds(10))).Success, address);
                    await inspect(view);
                }
                finally { popup.Close(); }
            });
            var wpfContracts = SharedOffScreen.ObjectContracts.Managed();
            await SharedOffScreen.NetworkProbe.VerifyAsync(url, wpfContracts, async (context, handler, verify) =>
            {
                using var network = new ChromiumWebBrowser("about:blank") { RequestContext = context, RequestHandler = handler };
                var ready = network.WaitForInitialLoadAsync();
                var popup = new Window { Width = 320, Height = 240, Content = network, Owner = window };
                popup.Show();
                try
                {
                    await Within(ready, "Network WPF");
                    await verify(network);
                }
                finally { popup.Close(); }
            });
            await SharedOffScreen.ObjectContracts.ControlAsync(browser, url, wpfContracts);
            await SharedOffScreen.RendererProbe.VerifyAsync(browser, wpfContracts);
            await browser.EvaluateScriptAsync("setTimeout(function fixtureThrow(){ throw new Error('fixture-uncaught'); }, 0)");
            var uncaught = await focus.Error.Task.WaitAsync(TimeSpan.FromSeconds(5));
            report["uncaught"] = uncaught;
            Require(uncaught.Message == "Uncaught Error: fixture-uncaught" &&
                uncaught.StackTrace.Single() is { FunctionName: "fixtureThrow", LineNumber: 1, ColumnNumber: 43, SourceName: "about:blank" },
                "uncaught JavaScript stack");
            await SharedOffScreen.ObjectContracts.RegistrationAsync(browser, wpfContracts);
            await SharedOffScreen.ObjectContracts.FramesAsync(browser.GetBrowser(), wpfContracts);
            await SharedOffScreen.BindingProbe.VerifyAsync(browser, browser.GetBrowser(), wpfContracts);
            await accessibility.VerifyAsync(browser, wpfContracts);
            await VerifyCommandsAsync(window, url, wpfContracts);
            await VerifyHooksAsync(window, url, wpfContracts);
            var textureProbe = new SharedOffScreen.TextureFrame();
            await VerifyWindowlessAsync(window, url, wpfContracts, textureProbe);
            var textureFrame = await textureProbe.WaitAsync();
            report["wpfTexture"] = new { textureFrame.Mode, textureFrame.Width, textureFrame.Height };
            report["wpfContracts"] = wpfContracts;
            report["relaunch"] = await handler.VerifyAsync(output, officialJavascript, await painted.Task);
            Require((uint)report["cefUiThread"] != (uint)report["ownerThread"], "CEF UI thread must differ from the WPF STA");
            report["browserId"] = browser.GetBrowser().Identifier;
            report["url"] = url;
            var script = browser.EvaluateScriptAsync("JSON.stringify(window.fixtureResult)");
            await Within(script, "official WPF script evaluation");
            var javascript = await script;
            Require(javascript.Success && javascript.Result is string result &&
                result == "{\"name\":\"CefSharp\",\"count\":42,\"ok\":true,\"entries\":[1,null,\"\u6d4b\u8bd5\"]}",
                "frozen JavaScript result");
            var scriptError = browser.EvaluateScriptAsync("throw new Error('fixture-js-error')");
            await Within(scriptError, "official WPF script error");
            var failure = await scriptError;
            Require(!failure.Success && failure.Message == "Uncaught Error: fixture-js-error\n@ about:blank:1:0",
                "frozen JavaScript error message");
            report["javascript"] = new { javascript.Result, exception = failure.Message };
            var resolved = await browser.EvaluateScriptAsync("new Promise(resolve => setTimeout(() => resolve(42), 20))",
                timeout: TimeSpan.FromSeconds(5));
            var rejected = await browser.EvaluateScriptAsPromiseAsync("await Promise.resolve(); throw new Error('fixture-rejected');",
                TimeSpan.FromSeconds(5));
            var wrapped = await browser.EvaluateScriptAsPromiseAsync("return await Promise.resolve('wrapped');", TimeSpan.FromSeconds(5));
            var timedOut = browser.EvaluateScriptAsPromiseAsync("await new Promise(() => {});", TimeSpan.FromMilliseconds(300));
            try { await Within(timedOut, "Promise timeout"); }
            catch (OperationCanceledException) { }
            Require(resolved.Success && resolved.Result is 42 && wrapped.Success && wrapped.Result is "wrapped" &&
                !rejected.Success && rejected.Message == "Error: fixture-rejected" && timedOut.IsCanceled, "Promise evaluation, rejection and timeout");
            report["promise"] = new { direct = resolved.Result, wrapped = wrapped.Result, rejection = rejected.Message, timeoutCanceled = timedOut.IsCanceled };
            Require(await childLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5)), "child load event on UI thread");
            await browser.EvaluateScriptAsync("const input = document.createElement('input'); input.id = 'focus-probe'; document.body.append(input); input.focus();");
            Require(await focus.Seen.Task.WaitAsync(TimeSpan.FromSeconds(5)), "focused node attributes");
            await browser.EvaluateScriptAsync("document.getElementById('focus-probe').remove()");
            await VerifyFindAndPrintAsync(browser, output);
            await VerifyInteractionsAsync(browser, output);
            var history = await browser.GetBrowser().GetHost().GetNavigationEntriesAsync(true).WaitAsync(TimeSpan.FromSeconds(5));
            Require(history.Count == 1 && history.Single().IsCurrent && history.Single().Url == url, "current navigation entry");
            using (var frame = browser.GetBrowser().GetFrameByName("script-frame"))
            {
                Require(frame != null, "script iframe is available");
                var owner = browser.GetBrowser();
                var ids = owner.GetFrameIdentifiers();
                var names = owner.GetFrameNames();
                var frames = owner.GetAllFrames();
                try
                {
                    using var found = owner.GetFrameByIdentifier(frame!.Identifier);
                    Require(ids.Count == owner.GetFrameCount() && ids.Contains(frame.Identifier) &&
                        names.Contains("script-frame") && found?.Name == frame.Name &&
                        frames.Count == ids.Count && frames.All(item => ids.Contains(item.Identifier)) &&
                        frames.Count(item => item.IsMain) == 1, "frame enumeration and lookup");
                }
                finally
                {
                    foreach (var item in frames) { item.Dispose(); }
                }
                var source = new TaskStringVisitor();
                frame!.GetSource(source);
                var markup = await source.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Require(markup.Contains("window.scope") && markup == await frame.GetSourceAsync().WaitAsync(TimeSpan.FromSeconds(5)),
                    "child frame source visitor and async result");
                frame.ExecuteJavaScriptAsync("document.body.textContent = 'child text'", "https://fixture.invalid/write.js", 1);
                var written = await frame.EvaluateScriptAsync("document.body.textContent");
                Require(written.Result is "child text", "script executed in child frame");
                var text = new TaskStringVisitor();
                frame.GetText(text);
                // The fixture iframe is hidden, so its rendered text can be empty.
                Require(await text.Task.WaitAsync(TimeSpan.FromSeconds(5)) ==
                    await frame.GetTextAsync().WaitAsync(TimeSpan.FromSeconds(5)), "child frame text");
                using var post = frame.CreateRequest(true);
                using var empty = frame.CreateRequest(false);
                Require(post.PostData != null && empty.PostData == null, "frame request post data initialization");
                var child = frame!.EvaluateScriptAsync("return window.scope;", scriptUrl: "https://fixture.invalid/child.js",
                    startLine: 10, useImmediatelyInvokedFuncExpression: true);
                await Within(child, "iframe script evaluation");
                Require((await child).Result is "child", "script executed in the named iframe");
                var childError = frame.EvaluateScriptAsync("throw new Error('frame-error')",
                    scriptUrl: "https://fixture.invalid/child.js", startLine: 10);
                await Within(childError, "iframe script error");
                Require((await childError).Message == "Uncaught Error: frame-error\n@ https://fixture.invalid/child.js:10:0",
                    "script error preserves resource name and line");
                var childPromise = await frame.EvaluateScriptAsPromiseAsync("return await Promise.resolve(window.scope);", TimeSpan.FromSeconds(5));
                Require(childPromise.Success && childPromise.Result is "child", "Promise executed in the named iframe");
                report["iframePromise"] = childPromise.Result;
            }

            report["binding"] = await binding.VerifyAsync((code, timeout) => browser.EvaluateScriptAsPromiseAsync(code, timeout));
            using var callback = binding.TakeCallback();
            var retained = await callback.ExecuteWithTimeoutAsync(TimeSpan.FromSeconds(5), "retained");
            Require(callback.CanExecute && retained.Success && retained.Result is "retained", "retained callback execution");
            callback.Dispose();
            Require(callback.IsDisposed && !callback.CanExecute, "disposed callback state");

            await WaitForVisualAsync(other, 160, 120);
            report["otherBinding"] = await otherBinding.VerifyAsync((code, timeout) => other.EvaluateScriptAsPromiseAsync(code, timeout),
                "FixtureBridge", pascalCase: true);
            using var otherCallback = otherBinding.TakeCallback();
            using (var browserContext = browser.GetBrowser().GetHost().RequestContext)
            {
                Require(browserContext.IsSame(firstContext), "Browser host request context identity");
            }
            report["cookies"] = await CookieFixture.VerifyAsync(url, firstContext, secondContext, sharedContext,
                () => browser.EvaluateScriptAsPromiseAsync(CookieFixture.ReadHeader),
                () => other.EvaluateScriptAsPromiseAsync(CookieFixture.ReadHeader));
            report["requests"] = await requests.VerifyAsync(code => browser.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)));
            report["resources"] = await requests.Resources.VerifyAsync(
                code => browser.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)),
                () => browser.LoadUrlAsync(url + "?resource-navigation=1"));
            await VerifySharedOffScreenAsync(url, output);
            var downloads = new DownloadFixture(url, output, () => Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
            browser.DownloadHandler = downloads;
            report["downloads"] = await downloads.VerifyAsync(StartDownload, ClickDownload);
            Require((await browser.LoadUrlAsync(url)).Success, "return to the browser fixture after downloads");
            using (var tools = browser.GetDevToolsClient())
            using (var otherTools = other.GetDevToolsClient())
            {
                Task<string> Execute(DevToolsClient target, string method, string? parameters) =>
                    ExecuteDevToolsAsync(target, method, parameters == null ? null : (Dictionary<string, object>)ReadJson(JsonSerializer.Deserialize<JsonElement>(parameters)));
                report["devTools"] = await DevToolsFixture.VerifyAsync(
                    (method, parameters) => Execute(tools, method, parameters),
                    (method, parameters) => Execute(otherTools, method, parameters),
                    handler => tools.DevToolsEvent += handler, handler => tools.DevToolsEvent -= handler,
                    () => browser.LoadUrlAsync(url + "?devtools=first"));
                report["devToolsArguments"] = await VerifyDevToolsArgumentsAsync(browser, tools);
                string next = url + "?devtools-context=2";
                Require((await other.LoadUrlAsync(next)).Success, "navigate the second browser with DevTools enabled");
                var context = await EvaluateAfterNavigationAsync(other);
                Require(context.Success && Equals(context.Result, next), "JavaScript after DevTools navigation: " + context.Message);
                report["devToolsNavigation"] = true;
                var view = await WaitForVisualAsync(browser);
                var screenshot = await tools.Page.CaptureScreenshotAsync();
                using var picture = new MemoryStream(screenshot.Data);
                using var image = new Bitmap(picture);
                Require(image.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Png.Guid &&
                    HasExpectedColors(image, view.PixelWidth, view.PixelHeight),
                    "official Page.captureScreenshot PNG pixels");
                report["devToolsScreenshot"] = true;
            }

            Task StartDownload(string address)
            {
                browser.GetBrowser().GetHost().StartDownload(address);
                return Task.CompletedTask;
            }

            async Task ClickDownload(string address)
            {
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                uint color = address.EndsWith("-deny", StringComparison.Ordinal) ? 0x45AC31u : 0x805EACu;
                void OnPaint(object? sender, PaintEventArgs frame)
                {
                    if (!frame.IsPopup && frame.Width > 20 && frame.Height > 20 &&
                        Pixel(frame.Buffer, frame.Width, 20, 20) == color)
                    {
                        ready.TrySetResult(true);
                    }
                }
                browser.Paint += OnPaint;
                try
                {
                    var link = await browser.LoadUrlAsync(address.Replace("/download?", "/download-link?"));
                    Require(link.Success, "navigate to the download link");
                    await Within(ready.Task, "render the download link");
                }
                finally { browser.Paint -= OnPaint; }
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    var host = browser.GetBrowser().GetHost();
                    var mouse = new MouseEvent(20, 20, CefEventFlags.None);
                    host.SendMouseMoveEvent(mouse, false);
                    host.SendMouseClickEvent(mouse, MouseButtonType.Left, false, 1);
                    host.SendMouseClickEvent(mouse, MouseButtonType.Left, true, 1);
                });
            }
            report["keyboard"] = await VerifyInputAsync(browser);
            wpfContracts.Add("wpf.pointer");
            await VerifyAudioAsync(browser, audio);
            await VerifyOffScreenAsync(url, output, report);
            using (var shared = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "process.json"))))
            {
                report["sharedTexture"] = shared.RootElement.GetProperty("probes").GetProperty("texture").GetString()!;
            }
            report["gui"] = await VerifyGuiAsync(window, browser, url, output, interactive, officialJavascript);
            await VerifyToolsWindowAsync(other);
            await VerifyPermissionAndUnloadAsync(url);
            wpfContracts.AddRange(new[] { "wpf.control", "popup.lifecycle", "browser.close", "host.search", "host.tools", "input.keyboard",
                "input.touch", "audio.capture", "drag.target", "drag.source", "dialog.file", "dialog.script", "menu.custom", "permission.media" });
            wpfContracts.Sort(StringComparer.Ordinal);
            if (officialJavascript)
            {
                await CloseOtherAsync();
                return;
            }

            var bitmap = await WaitForVisualAsync(browser);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var picture = File.Create(Path.Combine(output, "wpf.png"))) { png.Save(picture); }

            var otherBitmap = await WaitForVisualAsync(other, 160, 120);
            Require(other.GetBrowser().Identifier != browser.GetBrowser().Identifier &&
                bitmap.PixelWidth == 2 * otherBitmap.PixelWidth && bitmap.PixelHeight == 2 * otherBitmap.PixelHeight,
                "independent WPF view sizes and browser identities");
            report["secondWpfBrowserId"] = other.GetBrowser().Identifier;
            await CloseOtherAsync();
            var reload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.FrameLoadEnd += (_, frame) =>
            {
                if (frame.Frame.IsMain && frame.Url == url + "?retained=1") { reload.TrySetResult(frame.HttpStatusCode == 200); }
            };
            browser.Load(url + "?retained=1");
            await Within(reload.Task, "WPF navigation after the second browser closed");
            Require(await reload.Task, "retained WPF browser navigation");

            await VerifySettingsAsync(url);
            await VerifyChildWindowAsync(window, url, report);

            var runtime = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "CefSharp.Core.Runtime");
            using var sha = SHA256.Create();
            using var dll = File.OpenRead(runtime.Location);
            report["runtime"] = new { runtime.FullName, runtime.Location, sha256 = BitConverter.ToString(sha.ComputeHash(dll)).Replace("-", "") };
            File.WriteAllText(Path.Combine(output, "ready.json"), JsonSerializer.Serialize(report));
            await Within(WaitForFileAsync(Path.Combine(output, "processes-inspected")), "helper process inspection");
            window.Content = null;

            async Task CloseOtherAsync()
            {
                using var tools = officialJavascript ? null : other.GetDevToolsClient();
                var pending = tools?.ExecuteDevToolsMethodAsync<DevToolsMethodResponse>("Runtime.evaluate", new Dictionary<string, object>
                {
                    ["expression"] = "new Promise(() => {})",
                    ["awaitPromise"] = true
                });
                if (tools != null) { await ExecuteDevToolsAsync(tools, "Page.enable", null); }
                await requests.Resources.VerifyCloseAsync(code => other.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)), () =>
                {
                    views.Children.Remove(other);
                    other.Dispose();
                    return Task.CompletedTask;
                });
                report["resourceCloseCancelled"] = true;
                if (pending != null)
                {
                    try { await DevToolsFixture.Wait(pending, "DevTools command on closing WPF browser"); }
                    catch (DevToolsClientException error) when (error.Response?.Code == -32000)
                    {
                        report["devToolsCloseSettled"] = true;
                    }
                    Require(report.ContainsKey("devToolsCloseSettled"), "in-flight DevTools command closed with a protocol error");
                }
            }
        }

        private static async Task<string> ExecuteDevToolsAsync(DevToolsClient tools, string method, IDictionary<string, object>? parameters) =>
            (await tools.ExecuteDevToolsMethodAsync(method, parameters)).ResponseAsJsonString;

        private static async Task<JavascriptResponse> EvaluateAfterNavigationAsync(ChromiumWebBrowser browser)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (browser.CanExecuteJavascriptInMainFrame)
                {
                    var result = await browser.EvaluateScriptAsPromiseAsync("return location.href;", TimeSpan.FromSeconds(2));
                    if (result.Success || result.Message?.IndexOf("context", StringComparison.OrdinalIgnoreCase) < 0) { return result; }
                }
                await Task.Delay(20);
            }
            throw new TimeoutException("Main frame JavaScript context unavailable after navigation.");
        }

        private static object ReadJson(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(item => item.Name, item => ReadJson(item.Value)),
            JsonValueKind.Array => value.EnumerateArray().Select(ReadJson).ToArray(),
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.Null => null!,
            _ => value.GetBoolean()
        };

        private static async Task<object> VerifyDevToolsArgumentsAsync(ChromiumWebBrowser browser, DevToolsClient tools)
        {
            string instance = await ExecuteDevToolsAsync(tools, "Runtime.evaluate", new Dictionary<string, object> { ["expression"] = "({})" });
            string id = JsonSerializer.Deserialize<JsonElement>(instance).GetProperty("result").GetProperty("objectId").GetString()!;
            var result = await ExecuteDevToolsAsync(tools, "Runtime.callFunctionOn", new Dictionary<string, object>
            {
                ["objectId"] = id,
                ["functionDeclaration"] = "function(x) { return JSON.stringify(x); }",
                ["returnByValue"] = true,
                ["arguments"] = new object[] { new Dictionary<string, object>
                    { ["value"] = new object?[] { new Dictionary<string, object> { ["text"] = "测试" }, 42, null } } }
            });
            var nested = JsonSerializer.Deserialize<JsonElement>(result).GetProperty("result").GetProperty("value").GetString();
            Require(nested == "[{\"text\":\"测试\"},42,null]", "nested DevTools list and dictionary parameters");
            var host = browser.GetBrowser().GetHost();
            int messageId = host.GetNextDevToolsMessageId();
            int jsonId = host.GetNextDevToolsMessageId();
            using var observer = new DevToolsObserver(messageId, jsonId);
            using var registration = host.AddDevToolsMessageObserver(observer);
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                Require(host.SendDevToolsMessage("{\"id\":" + messageId +
                    ",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":\"'raw'\"}}"), "send a raw DevTools message");
                Require(host.ExecuteDevToolsMethod(jsonId, "Runtime.evaluate", "{\"expression\":\"'json'\"}") == jsonId,
                    "send a DevTools command with JSON arguments");
            });
            Require((await DevToolsFixture.Wait(observer.Raw.Task, "raw DevTools reply")).Contains("\"raw\"") &&
                (await DevToolsFixture.Wait(observer.Json.Task, "JSON DevTools reply")).Contains("\"json\""),
                "raw and structured DevTools results");
            string invalid = await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                try { host.ExecuteDevToolsMethod(0, "Runtime.evaluate", "[]"); }
                catch (Exception error) { return error.Message; }
                throw new InvalidOperationException("DevTools accepted a non-object parameter");
            });
            string wrongThread;
            try { host.ExecuteDevToolsMethod(0, "Runtime.evaluate", "{}"); throw new InvalidOperationException("Wrong-thread call succeeded"); }
            catch (Exception error) { wrongThread = error.Message; }
            Require(wrongThread.Contains("must be called on the CEF UI Thread"), "direct DevTools command requires CEF UI");
            return new { nested, invalid, wrongThread, rawMessage = true, jsonArguments = true };
        }

        private sealed class DevToolsObserver(int raw, int json) : IDevToolsMessageObserver
        {
            internal TaskCompletionSource<string> Raw { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<string> Json { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool OnDevToolsMessage(IBrowser browser, Stream message) => false;
            public void OnDevToolsAgentAttached(IBrowser browser) { }
            public void OnDevToolsAgentDetached(IBrowser browser) { }
            public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters) { }
            public void OnDevToolsMethodResult(IBrowser browser, int messageId, bool success, Stream result)
            {
                if (success && (messageId == raw || messageId == json))
                {
                    using var reader = new StreamReader(result);
                    (messageId == raw ? Raw : Json).TrySetResult(reader.ReadToEnd());
                }
            }
            public void Dispose() { }
        }

        private static async Task WaitForFileAsync(string path)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (File.Exists(path)) { return; }
                await Task.Delay(100);
            }
            throw new TimeoutException(path);
        }

        private static async Task Within(Task task, string operation)
        {
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20))) != task)
            {
                throw new TimeoutException(operation);
            }
            await task;
        }

        private static int Pixel(IntPtr pixels, int width, int x, int y) => Marshal.ReadInt32(pixels, (y * width + x) * 4) & 0xFFFFFF;
        private static async Task<BitmapSource> WaitForVisualAsync(ChromiumWebBrowser browser, int width = 320, int height = 240)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                await browser.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var image = browser.Template?.FindName(ChromiumWebBrowser.PartImageName, browser) as Image;
                if (image?.Source is BitmapSource bitmap && bitmap.PixelWidth >= width && bitmap.PixelHeight >= height &&
                    BitmapPixel(bitmap, bitmap.PixelWidth / 4) == Left && BitmapPixel(bitmap, bitmap.PixelWidth * 3 / 4) == Right)
                {
                    return bitmap;
                }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("The WPF image source did not display the expected pixels.");
        }

        private static Task VerifySharedOffScreenAsync(string url, string output) =>
            SharedOffScreen.BrowserScenario.RunAsync(url, output);

        private static async Task VerifySettingsAsync(string url)
        {
            using var settings = new BrowserSettings { BackgroundColor = 0xff275c94, Javascript = CefState.Disabled };
            using var control = new OffScreenBrowser(new Uri(new Uri(url), "/settings-page").AbsoluteUri,
                automaticallyCreateBrowser: false) { Size = new System.Drawing.Size(128, 96) };
            var loaded = control.WaitForInitialLoadAsync();
            control.CreateBrowser(browserSettings: settings);
            settings.BackgroundColor = 0xffabcdef;
            settings.Javascript = CefState.Enabled;
            Require((await loaded.WaitAsync(TimeSpan.FromSeconds(10))).Success && !settings.IsDisposed, "settings snapshot");
            using var frame = control.GetBrowser().MainFrame;
            var text = await frame.GetTextAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Require(text.Trim() == "disabled", "disabled inline JavaScript");
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(5))
            {
                using var image = control.ScreenshotOrNull();
                if (image != null && image.GetPixel(image.Width - 1, image.Height - 1).ToArgb() == unchecked((int)0xff275c94)) { return; }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("Browser settings background color was not preserved.");
        }

        private static async Task VerifyOffScreenAsync(string url, string output, IDictionary<string, object> report)
        {
            using var browser = new OffScreenBrowser(url + "?bitmap=1", automaticallyCreateBrowser: false)
            {
                Size = new System.Drawing.Size(320, 240)
            };
            var loaded = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser();
            await Within(loaded, "official OffScreen navigation");
            Require((await loaded).Success, "official OffScreen navigation status");
            var timer = Stopwatch.StartNew();
            bool validBitmap = false;
            while (!validBitmap && timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                using Bitmap? frame = browser.ScreenshotOrNull();
                validBitmap = frame != null && HasExpectedColors(frame);
                if (!validBitmap) { await Task.Delay(50); }
            }
            Require(validBitmap, "official ScreenshotOrNull pixels");

#pragma warning disable CS0618
            Task<Bitmap> next = browser.ScreenshotAsync(ignoreExistingScreenshot: true);
#pragma warning restore CS0618
            browser.GetBrowser().GetHost().Invalidate(PaintElementType.View);
            await Within(next, "official ScreenshotAsync");
            using (Bitmap screenshot = await next) { Require(HasExpectedColors(screenshot), "official ScreenshotAsync pixels"); }

            var capture = browser.CaptureScreenshotAsync();
            await Within(capture, "official DevTools capture");
            var encoded = await capture;
            using (var stream = new MemoryStream(encoded, writable: false))
            using (var png = new Bitmap(stream))
            {
                Require(png.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Png.Guid && HasExpectedColors(png), "DevTools PNG pixels");
            }
            File.WriteAllBytes(Path.Combine(output, "devtools.png"), encoded);
            report["bitmapBrowserId"] = browser.GetBrowser().Identifier;
            report["devToolsPngBytes"] = encoded.Length;
        }

        private static bool HasExpectedColors(Bitmap bitmap, int width = 320, int height = 240) =>
            bitmap.Width == width && bitmap.Height == height &&
            (bitmap.GetPixel(width / 4, height / 2).ToArgb() & 0xFFFFFF) == Left &&
            (bitmap.GetPixel(width * 3 / 4, height / 2).ToArgb() & 0xFFFFFF) == Right;

        private sealed class FindResults : IFindHandler
        {
            internal TaskCompletionSource<int> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnFindResult(IWebBrowser control, IBrowser browser, int identifier, int count,
                CefSharp.Structs.Rect selectionRect, int activeMatchOrdinal, bool finalUpdate)
            {
                if (finalUpdate) { Final.TrySetResult(count); }
            }
        }

        private static async Task VerifyFindAndPrintAsync(IWebBrowser browser, string output)
        {
            var host = browser.GetBrowser().GetHost();
            var previous = browser.FindHandler;
            var results = new FindResults();
            browser.FindHandler = results;
            try
            {
                await browser.EvaluateScriptAsync(@"(() => {
                    const text = document.createElement('div');
                    text.id = 'find-probe';
                    text.style = 'position:fixed;top:0;background:white;color:black';
                    text.textContent = 'needleOne needleOne needleone';
                    document.body.append(text);
                })()");
                host.Find("needleOne", true, true, false);
                Require(await results.Final.Task.WaitAsync(TimeSpan.FromSeconds(10)) == 2, "case sensitive matches");
                host.StopFinding(true);
                string path = Path.Combine(output, "search.pdf");
                Require(await browser.PrintToPdfAsync(path, new PdfPrintSettings { PageRanges = "1" })
                    .WaitAsync(TimeSpan.FromSeconds(15)), "PDF callback");
                string pdf = System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path));
                Require(pdf.StartsWith("%PDF-", StringComparison.Ordinal) &&
                    System.Text.RegularExpressions.Regex.Matches(pdf, @"/Type\s*/Page\b").Count == 1 &&
                    pdf.Contains("/Contents"), "single PDF page with content");
            }
            finally
            {
                browser.FindHandler = previous;
                await browser.EvaluateScriptAsync("document.getElementById('find-probe')?.remove()");
            }
        }

        private static async Task VerifyChildWindowAsync(Window window, string url, IDictionary<string, object> report)
        {
            const int childVisible = 0x50000000;
            using var parent = new HwndSource(new HwndSourceParameters("CEF HWND parent", 240, 180)
            {
                ParentWindow = new WindowInteropHelper(window).Handle,
                WindowStyle = childVisible
            });
            using var settings = new WindowInfo { RuntimeStyle = CefRuntimeStyle.Alloy };
            settings.SetAsPopup(parent.Handle, "Popup 标题");
            Require(settings.Style == 0x16cf0000 && settings.ParentWindowHandle == parent.Handle &&
                settings.WindowName == "Popup 标题" && settings.X == int.MinValue && settings.Y == int.MinValue &&
                settings.Width == int.MinValue && settings.Height == int.MinValue, "popup defaults");
            Require(NativeMethodWrapper.LoadCursorFromLibCef(9999) == IntPtr.Zero, "unknown cursor");
            settings.SetAsChild(parent.Handle);
            using var browser = new OffScreenBrowser(url + "?hwnd=1", automaticallyCreateBrowser: false);
            var close = new ChildCloseHandler();
            browser.LifeSpanHandler = close;
            var loaded = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser(settings);
            await Within(loaded, "HWND child navigation");
            Require((await loaded).Success, "HWND child navigation status");
            var native = browser.GetBrowser();
            IntPtr child = native.GetHost().GetWindowHandle();
            Require(child != IntPtr.Zero && IsWindow(child) && GetParent(child) == parent.Handle, "CEF attached a real child HWND");
            IntPtr owner = new WindowInteropHelper(window).Handle;
            NativeMethodWrapper.SetWindowParent(child, owner);
            Require(GetParent(child) == owner, "reparent browser HWND");
            NativeMethodWrapper.SetWindowParent(child, parent.Handle);
            Require(GetParent(child) == parent.Handle, "restore browser HWND");
            NativeMethodWrapper.SetWindowPosition(child, 0, 0, 180, 140);
            Require(GetClientRect(child, out var bounds) && bounds.Right - bounds.Left == 180 && bounds.Bottom - bounds.Top == 140,
                "CEF child HWND resized");
            report["childBrowserId"] = native.Identifier;
            report["childHwnd"] = child.ToInt64();
            native.CloseBrowser(forceClose: true);
            await Within(close.Closing.Task, "CEF HWND close request");
            Require(IsWindow(child), "the HWND host controls window destruction");
            parent.Dispose();
            await Within(close.Closed.Task, "CEF OnBeforeClose after HWND destruction");
            var timer = Stopwatch.StartNew();
            while (IsWindow(child) && timer.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(25); }
            Require(!IsWindow(child) && await close.Closed.Task == native.Identifier, "expected CEF child to close");
            report["childCloseThread"] = await close.Closing.Task;
        }

        private static int BitmapPixel(BitmapSource bitmap, int x)
        {
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(x, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
            return BitConverter.ToInt32(pixel, 0) & 0xFFFFFF;
        }

        private static void Require(bool passed, string operation)
        {
            if (!passed) { throw new InvalidOperationException(operation); }
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [StructLayout(LayoutKind.Sequential)]
        private struct WinRect
        {
            internal int Left;
            internal int Top;
            internal int Right;
            internal int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr window);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr window, out WinRect bounds);

        private sealed class ChildCloseHandler : LifeSpanHandler
        {
            internal TaskCompletionSource<uint> Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<int> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override bool DoClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
            {
                Closing.TrySetResult(GetCurrentThreadId());
                return true;
            }

            protected override void OnBeforeClose(IWebBrowser chromiumWebBrowser, IBrowser browser) =>
                Closed.TrySetResult(browser.Identifier);
        }
    }
}
