using CefSharp;
using CefSharp.OffScreen;
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        private sealed class Lifecycle : IFrameHandler
        {
            private readonly System.Collections.Concurrent.ConcurrentQueue<(string Id, string Action)> events = new();
            public void OnFrameCreated(IWebBrowser control, IBrowser browser, IFrame frame) =>
                events.Enqueue((frame.Identifier, "created"));
            public void OnFrameAttached(IWebBrowser control, IBrowser browser, IFrame frame, bool reattached) =>
                events.Enqueue((frame.Identifier, "attached"));
            public void OnFrameDetached(IWebBrowser control, IBrowser browser, IFrame frame) =>
                events.Enqueue((frame.Identifier, "detached"));
            public void OnMainFrameChanged(IWebBrowser control, IBrowser browser, IFrame oldFrame, IFrame newFrame) =>
                events.Enqueue((newFrame?.Identifier, "main"));

            internal string[] Trace(string id) => events.Where(item => item.Id == id).Select(item => item.Action).ToArray();
        }

        private sealed class FrameClient : IUrlRequestClient
        {
            internal readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly MemoryStream Body = new();
            internal bool? Authorize;
            internal bool AuthReleased;
            public bool GetAuthCredentials(bool proxy, string host, int port, string realm, string scheme, IAuthCallback callback)
            {
                if (!Authorize.HasValue || proxy || host != "127.0.0.1" || realm != "loopback") { return false; }
                if (Authorize.Value) { callback.Continue("user", "pass"); }
                else { callback.Cancel(); }
                AuthReleased = callback.IsDisposed;
                return true;
            }
            public void OnDownloadData(IUrlRequest request, Stream data) => data.CopyTo(Body);
            internal long Downloaded, Uploaded;
            internal int Completions;
            internal bool ResponseValid;
            internal bool Upload;
            public void OnDownloadProgress(IUrlRequest request, long current, long total) => Downloaded = current;
            public void OnUploadProgress(IUrlRequest request, long current, long total) => Uploaded = current;
            public void OnRequestComplete(IUrlRequest request)
            {
                Completions++;
                ResponseValid = !request.ResponseWasCached && request.Response is { StatusCode: 200, IsReadOnly: true };
                if (Upload)
                {
                    try
                    {
                        var response = request.Response;
                        if (response.ErrorCode != CefErrorCode.None || response.StatusText != "OK" ||
                            response.MimeType != "text/plain" || response.Charset != "utf-8" ||
                            response.GetHeaderByName("cache-control") != "no-store" ||
                            response.Headers["Content-Type"] != "text/plain; charset=utf-8")
                            throw new InvalidOperationException($"Upload response {response.StatusText} {response.MimeType} {response.Charset}");
                        try
                        {
                            response.SetHeaderByName("Cache-Control", "public", true);
                            throw new InvalidOperationException("Read-only header accepted");
                        }
                        catch (NotSupportedException) { }
                        ResponseValid &= response.GetHeaderByName("Cache-Control") == "no-store";
                    }
                    catch (Exception error) { Done.TrySetException(error); return; }
                }
                Done.TrySetResult(request.RequestStatus == UrlRequestStatus.Success ?
                    System.Text.Encoding.UTF8.GetString(Body.ToArray()) : request.RequestStatus.ToString());
            }
        }

        private static async Task VerifyUploadsAsync(IFrame frame, string url)
        {
            const string payload = "field=测试+%20";
            var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
            var path = Path.GetTempFileName();
            try
            {
                await File.WriteAllBytesAsync(path, bytes);
                foreach (bool file in new[] { false, true })
                {
                    using var request = frame.CreateRequest(false);
                    request.Url = new Uri(new Uri(url), "/upload").AbsoluteUri;
                    request.Method = "POST";
                    request.Flags = UrlRequestFlags.ReportUploadProgress;
                    request.Headers = new System.Collections.Specialized.NameValueCollection
                    {
                        { "X-Multi", "one" }, { "X-Multi", "two" }
                    };
                    if (request.IsReadOnly || request.Headers.GetValues("X-Multi")?.Length != 2)
                        throw new InvalidOperationException("Repeated request headers: " + request.Headers["X-Multi"]);
                    request.SetHeaderByName("X-Multi", "final", true);
                    request.SetHeaderByName("X-Multi", "ignored", false);
                    if (request.GetHeaderByName("x-multi") != "final")
                        throw new InvalidOperationException("Header overwrite");
                    request.InitializePostData();
                    var data = request.PostData;
                    using var element = data.CreatePostDataElement();
                    element.Bytes = bytes;
                    if (data.HasExcludedElements || data.IsReadOnly || element.IsReadOnly ||
                        !element.Bytes.SequenceEqual(bytes) || !data.AddElement(element) || !data.RemoveElement(element))
                        throw new InvalidOperationException("POST element round trip");
                    element.SetToEmpty();
                    if (element.Type != PostDataElementType.Empty || !data.AddElement(element))
                        throw new InvalidOperationException("Empty POST element");
                    data.RemoveElements();
                    // CefSharp retains its managed list after clearing the native body.
                    if (data.Elements.Count != 1 || !data.Elements.IsReadOnly || data.AddElement(element))
                        throw new InvalidOperationException("Cleared POST view");
                    using var upload = data.CreatePostDataElement();
                    if (file) { upload.File = path; }
                    else { upload.Bytes = bytes; }
                    if (!data.AddElement(upload)) { throw new InvalidOperationException("Attach POST"); }
                    var copy = data.Elements.Last();
                    if (file ? copy.File != path : !copy.Bytes.SequenceEqual(bytes))
                        throw new InvalidOperationException("POST snapshot");
                    var client = new FrameClient { Upload = true };
                    using var operation = await Cef.UIThreadTaskFactory.StartNew(() => file ? frame.CreateUrlRequest(request, client) : new UrlRequest(request, client));
                    var received = await client.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (client.Completions != 1 || !client.ResponseValid || client.Downloaded != client.Body.Length || client.Uploaded != bytes.Length)
                        throw new InvalidOperationException($"Progress {file} {client.Uploaded}/{client.Downloaded} {client.ResponseValid} {received}");
                    if (received != "final:" + payload)
                        throw new InvalidOperationException($"Upload file={file}: {received}");
                }
            }
            finally { File.Delete(path); }
        }

        private sealed class PageDisplay : CefSharp.Handler.DisplayHandler
        {
            internal volatile bool Seen;
            internal volatile bool Address;
            internal volatile bool ConsoleSeen;
            internal volatile bool Progress;
            internal volatile bool Tooltip;
            internal volatile bool Status;

            protected override void OnAddressChanged(IWebBrowser control, AddressChangedEventArgs args)
            {
                if (args.Address.EndsWith("?reload=1", StringComparison.Ordinal)) { Address = true; }
            }

            protected override bool OnConsoleMessage(IWebBrowser control, ConsoleMessageEventArgs args)
            {
                if (args.Message == "frame-console" && args.Source == "https://fixture.invalid/console.js" && args.Line == 1)
                    ConsoleSeen = true;
                return false;
            }

            protected override bool OnTooltipChanged(IWebBrowser control, ref string text)
            {
                if (text == "frame-tooltip") { Tooltip = true; }
                return true;
            }

            protected override void OnStatusMessage(IWebBrowser control, StatusMessageEventArgs args)
            {
                if (args.Value?.EndsWith("/frame-link", StringComparison.Ordinal) == true) { Status = true; }
            }

            protected override void OnLoadingProgressChange(IWebBrowser control, IBrowser browser, double progress)
            {
                if (progress == 1) { Progress = true; }
            }

            protected override void OnTitleChanged(IWebBrowser chromiumWebBrowser, TitleChangedEventArgs args)
            {
                if (args.Title == "CEF OffScreen fixture") { Seen = true; }
            }
        }

        private sealed class TextureProbe(ChromiumWebBrowser owner) : CefSharp.OffScreen.DefaultRenderHandler(owner)
        {
            internal readonly TaskCompletionSource<(string Mode, int Width, int Height)> Frame = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public override void OnAcceleratedPaint(PaintElementType type, CefSharp.Structs.Rect dirty, AcceleratedPaintInfo info)
            {
                if (type != PaintElementType.View) { return; }
                if (info.SharedTextureHandle == IntPtr.Zero || dirty.Width <= 0 || dirty.Height <= 0 ||
                    !Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
                    Frame.TrySetException(new InvalidOperationException("Invalid accelerated frame"));
                else
                    Frame.TrySetResult(("texture:" + info.Format, dirty.Width, dirty.Height));
            }

            public override void OnPaint(PaintElementType type, CefSharp.Structs.Rect dirty, IntPtr buffer, int width, int height)
            {
                if (type == PaintElementType.View && buffer != IntPtr.Zero && width > 0 && height > 0)
                    Frame.TrySetResult(("cpu", 0, 0));
            }
        }

        private static async Task<(string Mode, int Width, int Height)> VerifyTextureAsync(string url)
        {
            using var browser = new ChromiumWebBrowser(url + "?texture=1", automaticallyCreateBrowser: false,
                useLegacyRenderHandler: false);
            var probe = new TextureProbe(browser);
            browser.RenderHandler = probe;
            using var window = new WindowInfo();
            window.SetAsWindowless(IntPtr.Zero);
            window.SharedTextureEnabled = true;
            var loaded = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser(window);
            if (!(await loaded.WaitAsync(TimeSpan.FromSeconds(15))).Success)
                throw new InvalidOperationException("Shared texture navigation failed.");
            return await probe.Frame.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        private sealed class FrameProbe(ChromiumWebBrowser owner) : DefaultRenderHandler(owner)
        {
            internal readonly TaskCompletionSource<bool> Frame = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private bool viewRect;
            private bool screen;
            internal TaskCompletionSource<bool> ScreenChanged;

            public override CefSharp.Structs.Rect GetViewRect()
            {
                var rect = base.GetViewRect();
                viewRect = rect.Width == 160 && rect.Height == 120;
                return rect;
            }

            public override CefSharp.Structs.ScreenInfo? GetScreenInfo()
            {
                var info = base.GetScreenInfo();
                screen = info?.DeviceScaleFactor == 1;
                ScreenChanged?.TrySetResult(screen && Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
                return info;
            }

            public override void OnPaint(PaintElementType type, CefSharp.Structs.Rect dirty, IntPtr buffer, int width, int height)
            {
                if (type != PaintElementType.View || width != 160 || height != 120) { return; }
                if ((Marshal.ReadInt32(buffer, (60 * width + 80) * 4) & 0xffffff) == 0x1583ae)
                    Frame.TrySetResult(viewRect && screen && dirty.Width > 0 && dirty.Height > 0 &&
                        Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
            }
        }

        private static async Task VerifyExternalFramesAsync(string url)
        {
            using var view = new ChromiumWebBrowser(url + "?external=1", automaticallyCreateBrowser: false, useLegacyRenderHandler: false)
            {
                Size = new Size(160, 120)
            };
            using var window = new WindowInfo();
            window.SetAsWindowless(IntPtr.Zero);
            window.ExternalBeginFrameEnabled = true;
            var probe = new FrameProbe(view);
            view.RenderHandler = probe;
            var frame = probe.Frame;
            var loaded = view.WaitForInitialLoadAsync();
            view.CreateBrowser(window);
            if (!(await loaded.WaitAsync(TimeSpan.FromSeconds(15))).Success)
                throw new InvalidOperationException("External frame navigation failed.");
            var host = view.GetBrowser().GetHost();
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                probe.ScreenChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                host.NotifyScreenInfoChanged();
            });
            if (!await probe.ScreenChanged.Task.WaitAsync(TimeSpan.FromSeconds(5)))
                throw new InvalidOperationException("Screen change notification thread or scale");
            var script = await view.EvaluateScriptAsync(
                "requestAnimationFrame(() => document.body.innerHTML = '<div style=\"position:fixed;inset:0;background:#1583ae;z-index:99999\"></div>')");
            if (!script.Success) { throw new InvalidOperationException(script.Message); }
            for (int i = 0; i < 200 && !frame.Task.IsCompleted; i++)
            {
                host.SendExternalBeginFrame();
                await Task.Delay(25);
            }
            if (!frame.Task.IsCompletedSuccessfully || !await frame.Task)
                throw new InvalidOperationException("External frames did not deliver the requested pixels on CEF UI.");
        }

        private static async Task VerifyControlLifetimeAsync(ChromiumWebBrowser retained, string url, System.Collections.Generic.List<string> contracts)
        {
            var retainedId = retained.GetBrowser().Identifier;
            for (int i = 0; i < 2; i++)
            {
                using var view = new ChromiumWebBrowser(url + "?lifetime=1", automaticallyCreateBrowser: false);
                var adapter = ((CefSharp.Internals.IWebBrowserInternal)view).BrowserAdapter;
                var display = new PageDisplay();
                view.DisplayHandler = display;
                if (view.IsDisposed || view.IsBrowserInitialized || adapter.IsDisposed || view.DisplayHandler != display)
                    throw new InvalidOperationException("Unexpected control state before creation.");
                try
                {
                    view.GetBrowser();
                    throw new InvalidOperationException("Browser available before creation.");
                }
                catch (Exception error) when (error.GetType() == typeof(Exception)) { }

                var closed = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
                int starts = 0;
                void Started(object sender, FrameLoadStartEventArgs args)
                {
                    if (args.Frame.IsMain) { System.Threading.Interlocked.Increment(ref starts); }
                }
                view.FrameLoadStart += Started;
                view.FrameLoadStart -= Started;
                view.FrameLoadStart += Started;
                var initial = view.WaitForInitialLoadAsync();
                view.CreateBrowser();
                if (!(await initial.WaitAsync(TimeSpan.FromSeconds(15))).Success || !view.IsBrowserInitialized)
                    throw new InvalidOperationException("Control failed to initialize.");
                int id = view.GetBrowser().Identifier;
                if (id == retainedId || await Cef.UIThreadTaskFactory.StartNew(() => adapter.GetBrowser(id)?.Identifier) != id || starts != 1)
                    throw new InvalidOperationException("Adapter identity or initial subscription mismatch.");
                view.FrameLoadStart -= Started;
                view.DisplayHandler = null;
                view.LoadingStateChanged += (_, args) =>
                {
                    if (args.IsLoading) { return; }
                    try
                    {
                        bool valid = Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && view.DisplayHandler == null;
                        // Leave the native callback before tearing down the control.
                        closed.TrySetResult(Cef.UIThreadTaskFactory.StartNew(() =>
                        {
                            view.Dispose();
                            return valid ? starts : -1;
                        }));
                    }
                    catch (Exception error) { closed.TrySetException(error); }
                };
                view.Load(url + "?lifetime=2");
                int observed = await closed.Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
                if (observed != 1 || !view.IsDisposed ||
                    !adapter.IsDisposed || retained.GetBrowser().Identifier != retainedId)
                    throw new InvalidOperationException("Callback disposal or event removal failed.");
                try
                {
                    view.GetBrowser();
                    throw new InvalidOperationException("Browser available after disposal.");
                }
                catch (ObjectDisposedException) { }
            }
            contracts.Add("control.lifetime");
        }

        public static async Task RunAsync(string url, string output)
        {
            // Start the sandbox probe before opening any other browser in the consumer process.
            bool sandbox = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_SANDBOX") == "1";
            if (sandbox) { await VerifyRendererAsync(url, output); }
            using var browser = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false)
            {
                Size = new Size(320, 240)
            };
            var values = new ObjectContracts.Values();
            browser.AccessibilityHandler = values;
            var initial = browser.WaitForInitialLoadAsync();
            var lifecycle = new Lifecycle();
            browser.FrameHandler = lifecycle;
            var titles = new PageDisplay();
            browser.DisplayHandler = titles;
            using var settings = new BrowserSettings(autoDispose: true);
            var defaults = new System.Collections.Generic.SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach (var property in typeof(IBrowserSettings).GetProperties())
            {
                defaults.Add(property.Name, property.GetValue(settings));
            }
            settings.DefaultFontSize = 23;
            settings.WindowlessFrameRate = 24;
            settings.StandardFontFamily = "Arial";
            settings.ImageLoading = CefState.Disabled;
            settings.WebGl = CefState.Disabled;
            settings.LocalStorage = CefState.Disabled;
            browser.CreateBrowser(browserSettings: settings);
            var response = await initial.WaitAsync(TimeSpan.FromSeconds(15));
            if (!response.Success) { throw new InvalidOperationException($"Navigation failed: {response.ErrorCode}"); }
            await WaitForScriptContextAsync(browser);
            await VerifyTasksAsync();
            await VerifyGlobalsAsync(browser, url);
            await VerifySchemeAsync();
            var contracts = ObjectContracts.Managed();
            await ObjectContracts.ControlAsync(browser, url, contracts);
            using (var probe = new NetworkProbe())
            using (var network = new ChromiumWebBrowser("about:blank", requestContext: probe.Context, automaticallyCreateBrowser: false))
            {
                network.RequestHandler = probe.Requests;
                var ready = network.WaitForInitialLoadAsync();
                network.CreateBrowser();
                await ready.WaitAsync(TimeSpan.FromSeconds(10));
                await probe.VerifyAsync(network, url, contracts);
            }
            await VerifyCloseAsync(url);
            contracts.Add("browser.close");
            contracts.Add("popup.lifecycle");
            await VerifyControlLifetimeAsync(browser, url, contracts);
            await VerifyExternalFramesAsync(url);
            var (texture, textureWidth, textureHeight) = OperatingSystem.IsWindows() ? await VerifyTextureAsync(url) : ("unsupported", 0, 0);
            contracts.Add("render.external");
            var host = browser.GetBrowser().GetHost();
            var rate = await Cef.UIThreadTaskFactory.StartNew(() => host.WindowlessFrameRate);
            if (!settings.IsDisposed || rate != 24)
            {
                throw new InvalidOperationException($"Browser settings lifetime or frame rate mismatch: {settings.IsDisposed}, {rate}");
            }
            await SharedOffScreen.RendererProbe.VerifyAsync(browser, contracts);
            await ObjectContracts.RegistrationAsync(browser, contracts);
            await SharedOffScreen.ObjectContracts.FramesAsync(browser.GetBrowser(), contracts);
            await SharedOffScreen.BindingProbe.VerifyAsync(browser, browser.GetBrowser(), contracts);
            await values.VerifyAsync(host, contracts);
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoading(object sender, LoadingStateChangedEventArgs args)
            {
                if (!args.IsLoading)
                {
                    loaded.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
                }
            }
            browser.LoadingStateChanged += OnLoading;
            var observations = await RunAsync(browser, async () =>
            {
                var result = await browser.LoadUrlAsync(url + "?reload=1").WaitAsync(TimeSpan.FromSeconds(15));
                if (!result.Success) { throw new InvalidOperationException($"Reload failed: {result.ErrorCode}"); }
                if (!await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10)))
                {
                    throw new InvalidOperationException("Loading callback did not run on the CEF UI thread.");
                }
                browser.LoadingStateChanged -= OnLoading;
                await WaitForScriptContextAsync(browser);
            }, output);
            File.WriteAllText(Path.Combine(output, "observations.json"), JsonSerializer.Serialize(observations));
            var hashes = new
            {
                business = Digest(typeof(BrowserScenario)),
                control = Digest(typeof(ChromiumWebBrowser)),
                runtime = Digest(typeof(CefSharp.Core.Cef))
            };
            var font = await browser.EvaluateScriptAsync("getComputedStyle(document.body).fontSize");
            if (!font.Success || font.Result is not string) { throw new InvalidOperationException("CSS font probe failed"); }
            using (var frame = browser.GetBrowser().MainFrame)
            {
                var html = await frame.GetSourceAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (!html.Contains("fixtureResult")) { throw new InvalidOperationException("Main frame source missing."); }
            }
            await DevToolsProbe.VerifyDomainsAsync(browser.GetBrowser(), contracts);
            await VerifyEditingAsync(browser, titles);
            var frameEvents = await VerifyFramesAsync(browser, url, lifecycle);
            foreach (bool allow in new[] { false, true })
            {
                using var request = new Request { Url = new Uri(new Uri(url), "/basic-auth").AbsoluteUri,
                    Method = "GET", Flags = UrlRequestFlags.AllowStoredCredentials | UrlRequestFlags.SkipCache };
                var client = new FrameClient { Authorize = allow };
                using var operation = await Cef.UIThreadTaskFactory.StartNew(() => new UrlRequest(request, client));
                string result = await client.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (!client.AuthReleased || client.Completions != 1 || (result == "authenticated") != allow)
                    throw new InvalidOperationException($"Basic auth {allow} {client.AuthReleased} {result}");
            }
            await VerifyCertificatesAsync();
            if (!sandbox) { await VerifyRendererAsync(url); }
            contracts.Add("process.tasks");
            contracts.Add("process.schemes");
            contracts.Add("request.renderer");
            contracts.AddRange(new[] { "request.auth", "request.certificate", "request.upload", "settings.effects", "frame.lifecycle", "frame.navigation", "frame.edit", "page.display" });
            contracts.Sort(StringComparer.Ordinal);
            var process = new
            {
                probes = new { texture, textureWidth, textureHeight, titles.Tooltip, titles.Status, frameEvents, defaults, defaultFontSize = font.Result, titleChanged = titles.Seen, frameSource = "fixture" },
                contracts,
                pid = Environment.ProcessId,
                runtime = RuntimeInformation.FrameworkDescription,
                rid = RuntimeInformation.RuntimeIdentifier,
                host = typeof(ChromiumWebBrowser).FullName,
                commit = typeof(BrowserScenario).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    .InformationalVersion.Split('+')[^1],
                images = hashes,
                events = new[]
                {
                    "CefSharp/0x060004ad:script-result",
                    "CefSharp/0x060004aa:promise-result",
                    "CefSharp.OffScreen/0x14000008:loaded:CEF_UI",
                    "CefSharp.OffScreen/0x0600008c:reload-result"
                }
            };
            File.WriteAllText(Path.Combine(output, "process.json"), JsonSerializer.Serialize(process));
            File.WriteAllText(Path.Combine(output, "images.json"), JsonSerializer.Serialize(hashes));
        }

        private static async Task VerifyEditingAsync(ChromiumWebBrowser control, PageDisplay display)
        {
            var browser = control.GetBrowser();
            using var frame = browser.MainFrame;
            // The official CEF console reports line 1 even when the requested start line is 7.
            frame.ExecuteJavaScriptAsync("console.log('frame-console')", "https://fixture.invalid/console.js", 7);
            var setup = await frame.EvaluateScriptAsync("""
                const field = document.createElement('input');
                field.id = 'edit-probe';
                field.value = 'sample';
                document.body.append(field);
                field.focus();
                const link = document.createElement('a');
                link.href = '/frame-link';
                link.title = 'frame-tooltip';
                link.style = 'position:fixed;left:0;top:0;width:90px;height:50px;z-index:20';
                document.body.append(link);
                document.activeElement === field
                """);
            if (setup.Result is not true) { throw new InvalidOperationException("Editor focus failed."); }
            async Task Expect(string expression)
            {
                for (int attempt = 0; attempt < 80; attempt++)
                {
                    if ((await frame.EvaluateScriptAsync(expression)).Result is true) { return; }
                    await Task.Delay(25);
                }
                throw new InvalidOperationException("Editing or history check failed: " + expression);
            }

            frame.SelectAll();
            await Expect("field.selectionStart === 0 && field.selectionEnd === 6");
            frame.Delete();
            await Expect("field.value === ''");
            frame.Undo();
            await Expect("field.value === 'sample'");
            frame.Redo();
            await Expect("field.value === ''");
            await Cef.UIThreadTaskFactory.StartNew(() =>
                browser.GetHost().SendMouseMoveEvent(new MouseEvent(20, 20, CefEventFlags.None), false));
            for (int i = 0; i < 40 && (!display.Tooltip || !display.Status); i++) { await Task.Delay(25); }
            if (!display.Seen || !display.Address || !display.ConsoleSeen || !display.Progress)
                throw new InvalidOperationException($"Page callbacks: {display.Seen}, {display.Address}, {display.ConsoleSeen}, {display.Progress}");
        }

        private sealed class LoadingProbe(IWebBrowser view, string target, string cancelled) : ILoadHandler
        {
            internal bool Started, Finished, Loading, Idle, Aborted;
            private bool Matches(IWebBrowser control) =>
                ReferenceEquals(view, control) && Cef.CurrentlyOnThread(CefThreadIds.TID_UI);

            public void OnLoadingStateChange(IWebBrowser control, LoadingStateChangedEventArgs args)
            {
                if (!Matches(control)) { return; }
                if (args.IsLoading) { Loading = true; }
                else if (Loading) { Idle = true; }
            }

            public void OnFrameLoadStart(IWebBrowser control, FrameLoadStartEventArgs args)
            {
                if (Matches(control) && args.Frame.IsMain && args.Url == target) { Started = true; }
            }

            public void OnFrameLoadEnd(IWebBrowser control, FrameLoadEndEventArgs args)
            {
                if (Started && Matches(control) && args.Frame.IsMain && args.Url == target && args.HttpStatusCode == 200)
                    Finished = true;
            }

            public void OnLoadError(IWebBrowser control, LoadErrorEventArgs args)
            {
                if (Matches(control) && args.Frame.IsMain && args.FailedUrl == cancelled && args.ErrorCode == CefErrorCode.Aborted)
                    Aborted = true;
            }
        }

        public static async Task VerifyNavigationAsync(IWebBrowser control, string previous, System.Collections.Generic.List<string> contracts)
        {
            var browser = control.GetBrowser();
            using var main = browser.MainFrame;
            using var focused = browser.FocusedFrame;
            if (focused?.Identifier != main.Identifier || !focused.IsMain)
                throw new InvalidOperationException("Focused frame does not identify the loaded main document.");
            contracts.Add("browser.focused");
            var next = previous + "?history=1";
            async Task CheckHistoryAsync(bool back, bool forward)
            {
                for (int attempt = 0; attempt < 100; attempt++)
                {
                    if (!control.IsLoading && control.CanGoBack == back && control.CanGoForward == forward &&
                        control.CanExecuteJavascriptInMainFrame) { return; }
                    await Task.Delay(20);
                }
                throw new InvalidOperationException("Control history or script state did not settle.");
            }
            await CheckHistoryAsync(false, false);
            async Task Navigate(Action move, string expected, bool cancel = false)
            {
                var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var aborted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool started = false;
                void Failed(object sender, LoadErrorEventArgs args)
                {
                    if (args.Frame.IsMain && args.FailedUrl == expected)
                        aborted.TrySetResult(args.ErrorCode == CefErrorCode.Aborted);
                }
                void Changed(object sender, LoadingStateChangedEventArgs args)
                {
                    if (args.IsLoading)
                    {
                        if (!browser.IsLoading) { arrived.TrySetException(new InvalidOperationException("Missing loading state")); }
                        started = true;
                        if (cancel) { browser.StopLoad(); }
                        return;
                    }
                    if (!started) { return; }
                    using var current = browser.MainFrame;
                    arrived.TrySetResult(!browser.IsLoading && current.Url == (cancel ? previous : expected));
                }
                control.LoadingStateChanged += Changed;
                control.LoadError += Failed;
                try
                {
                    move();
                    if (!await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10)) ||
                        (cancel && !await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10))))
                        throw new InvalidOperationException("Unexpected navigation outcome for " + expected);
                    await WaitForScriptContextAsync(control);
                }
                finally
                {
                    control.LoadingStateChanged -= Changed;
                    control.LoadError -= Failed;
                }
            }
            if (browser.CanGoBack || browser.CanGoForward) { throw new InvalidOperationException("Initial history"); }
            await Navigate(() => main.LoadUrl(next), next);
            if (!browser.CanGoBack || browser.CanGoForward) { throw new InvalidOperationException("New history"); }
            contracts.Add("frame.load");
            if (control is not ChromiumWebBrowser)
            {
                using var current = browser.MainFrame;
                await VerifyUploadsAsync(current, previous);
                contracts.Add("request.upload");
            }
            await CheckHistoryAsync(true, false);
            await Navigate(browser.GoBack, previous);
            await CheckHistoryAsync(false, true);
            contracts.Add("browser.back");
            if (browser.CanGoBack || !browser.CanGoForward) { throw new InvalidOperationException("Back history"); }
            await Navigate(browser.GoForward, next);
            contracts.Add("browser.forward");
            if (!browser.CanGoBack || browser.CanGoForward) { throw new InvalidOperationException("Forward history"); }
            contracts.Add("browser.canBack");
            contracts.Add("browser.canForward");
            await Navigate(browser.GoBack, previous);
            foreach (bool ignoreCache in new[] { false, true })
            {
                await Navigate(() => browser.Reload(ignoreCache), previous);
                if ((await control.EvaluateScriptAsync("performance.getEntriesByType('navigation')[0].type")).Result is not "reload")
                    throw new InvalidOperationException("Expected a document reload.");
            }
            contracts.Add("browser.reload");
            string slow = new Uri(new Uri(previous), "/frame-delay?cancel").AbsoluteUri;
            using var active = browser.MainFrame;
            var handler = new LoadingProbe(control, next, slow);
            var original = control.LoadHandler;
            control.LoadHandler = handler;
            try
            {
                if (!ReferenceEquals(control.LoadHandler, handler)) throw new InvalidOperationException("Load handler assignment");
                await Navigate(() => active.LoadUrl(slow), slow, true);
                contracts.Add("browser.stop");
                var pending = control.WaitForNavigationAsync(TimeSpan.FromSeconds(10), default);
                var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Ended(object sender, FrameLoadEndEventArgs args)
                {
                    if (args.Frame.IsMain && args.Frame.Url == next)
                        ended.TrySetResult(args.HttpStatusCode == 200 && args.Browser.Identifier == browser.Identifier);
                }
                control.FrameLoadEnd += Ended;
                try
                {
                    control.LoadUrl(next);
                    var observed = await pending.WaitAsync(TimeSpan.FromSeconds(12));
                    if (!observed.Success || observed.HttpStatusCode != 200 || observed.ErrorCode != CefErrorCode.None ||
                        !await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)))
                        throw new InvalidOperationException("Control navigation completion");
                }
                finally { control.FrameLoadEnd -= Ended; }
                var restored = await control.LoadUrlAsync(previous).WaitAsync(TimeSpan.FromSeconds(10));
                if (!restored.Success || restored.HttpStatusCode != 200 || restored.ErrorCode != CefErrorCode.None)
                    throw new InvalidOperationException("Control navigation restore");
                await WaitForScriptContextAsync(control);
                if (!handler.Finished || !handler.Idle || !handler.Aborted)
                    throw new InvalidOperationException($"Load callbacks {handler.Started}/{handler.Finished}/{handler.Loading}/{handler.Idle}/{handler.Aborted}");
            }
            finally { control.LoadHandler = original; }
            if (!ReferenceEquals(control.LoadHandler, original)) throw new InvalidOperationException("Load handler restore");
            contracts.Add("control.handlers");
            contracts.Add("control.navigation");
            contracts.Add("browser.loading");
        }

        private static async Task<string[]> VerifyFramesAsync(ChromiumWebBrowser control, string url, Lifecycle lifecycle)
        {
            var result = await control.EvaluateScriptAsPromiseAsync("""
                const form = document.createElement('form');
                const key = crypto.randomUUID();
                form.innerHTML = '<input name="value" value="frame"><img src="/frame-image?' + key + '">';
                document.body.append(form);
                const child = url => new Promise(resolve => {
                    const f = document.createElement('iframe');
                    f.name = 'duplicate';
                    f.onload = () => resolve(true);
                    f.src = url;
                    document.body.append(f);
                });
                await Promise.all([child('/frame-delay'), child('/frame-delay?second')]);
                if (await (await fetch('/frame-image-count?' + key)).text() !== '0') return 'image loaded';
                if (document.createElement('canvas').getContext('webgl')) return 'WebGL enabled';
                try {
                    if (window.localStorage) return 'storage enabled';
                } catch (e) { if (e.name !== 'SecurityError') throw e; }
                return new FormData(form).get('value');
                """, TimeSpan.FromSeconds(10));
            if (result.Result is not "frame") { throw new InvalidOperationException("Frame fixture: " + result.Result + " " + result.Message); }
            var browser = control.GetBrowser();
            var frames = browser.GetAllFrames();
            try
            {
                var names = browser.GetFrameNames();
                var ids = browser.GetFrameIdentifiers();
                using var found = browser.GetFrameByName("duplicate");
                if (found == null || names.Count(name => name == "duplicate") != 2 ||
                    frames.Count != browser.GetFrameCount() || ids.Count != frames.Count ||
                    frames.Any(frame => !ids.Contains(frame.Identifier)))
                {
                    throw new InvalidOperationException("Dynamic frame enumeration failed.");
                }
                using var target = browser.GetFrameByIdentifier(found.Identifier);
                string id = target.Identifier;
                var client = new FrameClient();
                using var get = target.CreateRequest(false);
                get.Url = new Uri(new Uri(url), "/frame-delay?client").AbsoluteUri;
                get.Method = "GET";
                using var operation = await Cef.UIThreadTaskFactory.StartNew(() => target.CreateUrlRequest(get, client));
                if (await client.Done.Task.WaitAsync(TimeSpan.FromSeconds(10)) != "ready")
                    throw new InvalidOperationException("Frame URL request failed.");
                await VerifyUploadsAsync(target, url);
                using var request = target.CreateRequest(true);
                string postUrl = new Uri(new Uri(url), "/frame-post").AbsoluteUri;
                request.Url = postUrl;
                request.Method = "POST";
                var original = request.PostData;
                original.AddData("value=original", System.Text.Encoding.UTF8);
                using var upload = new PostData();
                upload.AddData("value=frame", System.Text.Encoding.UTF8);
                request.PostData = upload;
                if (!ReferenceEquals(original, request.PostData) || original.IsDisposed)
                    throw new InvalidOperationException("Replacing the native POST changed the cached wrapper.");
                var posted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnEnd(object sender, FrameLoadEndEventArgs args)
                {
                    if (args.Url == postUrl) { posted.TrySetResult(!args.Frame.IsMain && args.HttpStatusCode == 200); }
                }
                control.FrameLoadEnd += OnEnd;
                try
                {
                    target.LoadRequest(request);
                    if (!await posted.Task.WaitAsync(TimeSpan.FromSeconds(10)))
                        throw new InvalidOperationException("Frame POST did not reach the child.");
                }
                finally { control.FrameLoadEnd -= OnEnd; }
                var body = await control.EvaluateScriptAsync("""
                    Array.from(document.querySelectorAll('iframe[name=duplicate]')).some(f =>
                        f.contentDocument.body.textContent.includes('value=frame'))
                    """);
                if (body.Result is not true) { throw new InvalidOperationException("Incorrect frame POST body."); }
                await control.EvaluateScriptAsync("document.querySelectorAll('iframe[name=duplicate]').forEach(f => f.remove())");
                for (int i = 0; i < 250 && (target.IsValid || browser.GetFrameNames().Contains("duplicate")); i++)
                {
                    await Task.Delay(20);
                }
                if (target.IsValid || browser.GetFrameNames().Contains("duplicate"))
                    throw new InvalidOperationException($"Detached frame valid={target.IsValid}, names={string.Join(",", browser.GetFrameNames())}");
                try
                {
                    await target.GetTextAsync().WaitAsync(TimeSpan.FromSeconds(2));
                    throw new InvalidOperationException("Detached frame accepted a content request.");
                }
                catch (Exception error) when (error.GetType() == typeof(Exception)) { }
                for (int i = 0; i < 100 && !lifecycle.Trace(id).Contains("detached"); i++) { await Task.Delay(20); }
                var trace = lifecycle.Trace(id);
                if (!trace.SequenceEqual(new[] { "created", "attached", "detached" }))
                    throw new InvalidOperationException("Frame lifecycle: " + string.Join(",", trace));
                await VerifyChildNavigationAsync(control);
                return trace;
            }
            finally
            {
                foreach (var frame in frames) { frame.Dispose(); }
            }
        }

        private static async Task VerifyChildNavigationAsync(ChromiumWebBrowser control)
        {
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnError(object sender, LoadErrorEventArgs args)
            {
                if (args.FailedUrl.EndsWith("/request-failure", StringComparison.Ordinal))
                    failed.TrySetResult(!args.Frame.IsMain && args.ErrorCode != CefErrorCode.None);
            }
            control.LoadError += OnError;
            try
            {
                var cross = await control.EvaluateScriptAsPromiseAsync("""
                    const f = document.createElement('iframe');
                    f.name = 'other-origin';
                    const loaded = new Promise(resolve => f.onload = () => resolve(true));
                    f.src = 'http://localhost:' + location.port + '/frame-delay';
                    document.body.append(f);
                    await loaded;
                    return f.contentDocument === null;
                    """, TimeSpan.FromSeconds(10));
                using var child = control.GetBrowser().GetFrameByName("other-origin");
                if (cross.Result is not true || child == null || child.IsMain || new Uri(child.Url).Host != "localhost")
                    throw new InvalidOperationException("Cross-origin frame lookup failed.");
                await control.EvaluateScriptAsync("document.querySelector('iframe[name=other-origin]').src = '/request-failure'");
                if (!await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)))
                    throw new InvalidOperationException("Subframe failure attributed to the main frame.");
            }
            finally { control.LoadError -= OnError; }
        }

        public static async Task WaitForScriptContextAsync(IWebBrowser browser)
        {
            // CEF load completion and the renderer context notification travel independently.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!browser.CanExecuteJavascriptInMainFrame)
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException($"Main V8 context missing after loading {browser.Address}.");
                }
                await Task.Delay(10);
            }
        }

        private static string Digest(Type type)
        {
            string path = type.Assembly.Location;
            return path.Length == 0 ? type.Module.ModuleVersionId.ToString() :
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        }
    }
}
