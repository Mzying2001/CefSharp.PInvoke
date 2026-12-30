using CefSharp;
using CefSharp.Callback;
using CefSharp.Internals;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kind = CefSharp.Enums.ValueType;

namespace SharedOffScreen
{
    public static class ObjectContracts
    {
        private static void Check(bool valid, string name)
        {
            if (!valid) { throw new InvalidOperationException(name); }
        }

        public static async Task ControlAsync(IWebBrowser view, string url, List<string> results, bool windowless = true)
        {
            var adapter = ((IWebBrowserInternal)view).BrowserAdapter;
            var browser = view.GetBrowser();
            int id = browser.Identifier;
            Check(view.IsBrowserInitialized && !view.IsDisposed && !adapter.IsDisposed &&
                view.BrowserCore.Identifier == id && view.Address == url, "Loaded browser control state");
            Check(ReferenceEquals(view.JavascriptObjectRepository, adapter.JavascriptObjectRepository) &&
                adapter.JavascriptObjectRepository != null, "Control and adapter share a JavaScript repository");
            Check(await Cef.UIThreadTaskFactory.StartNew(() =>
                view.TryGetBrowserCoreById(id, out var found) && found.Identifier == id &&
                adapter.GetBrowser(id)?.Identifier == id &&
                !view.TryGetBrowserCoreById(-1, out var missing) && missing == null &&
                adapter.GetBrowser(-1) == null), "Adapter browser lookup and unknown ID");
            results.Add("control.identity");
            await VerifyHostAsync(browser.GetHost(), url, windowless, results);
            await HostOperations.VerifyAsync(view, results);
            await BrowserScenario.VerifyNavigationAsync(view, url, results);
            await ResourceProbe.VerifyAsync(view, results);
            await MenuProbe.VerifyAsync(view, results);
        }

        private sealed class History : INavigationEntryVisitor
        {
            internal readonly TaskCompletionSource<bool> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly List<(NavigationEntry Entry, bool Current, int Index, int Total)> Entries = new();
            internal bool OnUi = true;

            public bool Visit(NavigationEntry entry, bool current, int index, int total)
            {
                OnUi &= Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
                Entries.Add((entry, current, index, total));
                return true;
            }

            public void Dispose() => Released.TrySetResult(true);
        }

        private static async Task VerifyHostAsync(IBrowserHost host, string url, bool windowless, List<string> results)
        {
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                Check(host.WindowRenderingDisabled == windowless, "Host rendering mode");
                var visible = host.GetVisibleNavigationEntry();
                Check(visible?.Url == url && visible.HttpStatusCode == 200, "Visible navigation entry");
            });
            results.Add("host.mode");
            foreach (bool currentOnly in new[] { false, true })
            {
                var history = new History();
                await Cef.UIThreadTaskFactory.StartNew(() => host.GetNavigationEntries(history, currentOnly));
                await history.Released.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var current = history.Entries.Single(e => e.Current);
                Check(history.OnUi && current.Entry.Url == url && current.Index >= 0 && current.Index < current.Total &&
                    history.Entries.Count == (currentOnly ? 1 : current.Total), "Current and full navigation history");
            }
            results.Add("host.history");
            if (!windowless) { return; }
            var rate = await Cef.UIThreadTaskFactory.StartNew(() => host.WindowlessFrameRate);
            var changed = rate == 25 ? 30 : 25;
            try
            {
                host.WindowlessFrameRate = changed;
                Check(await Cef.UIThreadTaskFactory.StartNew(() => host.WindowlessFrameRate == changed), "Frame rate update");
            }
            finally
            {
                host.WindowlessFrameRate = rate;
            }
            Check(await Cef.UIThreadTaskFactory.StartNew(() => host.WindowlessFrameRate == rate), "Frame rate restore");
            results.Add("host.rate");
        }

        private static void VerifyDragData(List<string> results)
        {
            using (var data = DragData.Create())
            {
                data.FileName = "payload.txt";
                data.IsFile = data.IsLink = data.IsFragment = true;
                Check(data.FileName == "payload.txt" && data.IsFile && data.IsLink && data.IsFragment, "drag snapshot");
                const string metadata = "text/plain:example.txt:https://example.test/drag";
                data.FragmentBaseUrl = "https://example.test/";
                data.FragmentText = "Drag 内容";
                data.FragmentHtml = "<b>Drag</b>";
                data.LinkUrl = "https://example.test/drag";
                data.LinkTitle = "Drag";
                data.LinkMetaData = metadata;
                data.AddFile(Path.Combine(Path.GetTempPath(), "fixture.txt"), "fixture.txt");
                using var copy = data.Clone();
                data.ClearFilenames();
                Check(copy.LinkMetaData == metadata && copy.FragmentBaseUrl == "https://example.test/" &&
                    copy.Image == null && copy.ImageHotspot.X == 0 && copy.ImageHotspot.Y == 0, $"drag metadata {copy.LinkMetaData} / {copy.FragmentBaseUrl} / {copy.HasImage} / {copy.ImageHotspot.X},{copy.ImageHotspot.Y}");
                Check(!copy.IsDisposed && copy.GetFileContents(null) == 0, "drag without file contents");
                Check(copy.FragmentText == "Drag 内容" && copy.FragmentHtml == "<b>Drag</b>" &&
                    copy.LinkUrl == "https://example.test/drag" && copy.LinkTitle == "Drag" &&
                    copy.FileNames.Count == 1 && copy.FilePaths.Count == 1 && data.FileNames.Count == 0 &&
                    !copy.IsReadOnly && !copy.HasImage, "drag payload clone and file isolation");
                copy.ResetFileContents();
                Check(copy.GetFileContents(null) == 0 && copy.FilePaths.Count == 1 &&
                    copy.FragmentText == "Drag 内容" && !copy.IsDisposed, "drag reset preserves file references and text");
                copy.Dispose();
                Check(copy.IsDisposed, "drag disposal");
            }
            results.Add("drag.payload");
            results.Add("drag.reset");
        }

        private static void VerifyRequest(IRequest request, List<string> results)
        {
            const string target = "https://fixture.invalid/submit";
            const string origin = "https://fixture.invalid/source";
            Check(!request.IsDisposed && !request.IsReadOnly && request.Identifier == 0, "fresh request");
            Check(request.ResourceType == ResourceType.SubResource && request.TransitionType == TransitionType.Explicit,
                $"fresh request classification {request.ResourceType} / {request.TransitionType}");
            request.Url = target;
            request.Method = "POST";
            request.Flags = UrlRequestFlags.SkipCache;
            request.SetReferrer(origin, ReferrerPolicy.NeverClearReferrer);
            Check(request.Url == target && request.Method == "POST" && request.Flags == UrlRequestFlags.SkipCache &&
                request.ReferrerUrl == origin && request.ReferrerPolicy == ReferrerPolicy.NeverClearReferrer, "request metadata");
            request.Headers = new System.Collections.Specialized.NameValueCollection { { "X-Test", "one" } };
            request.SetHeaderByName("X-Test", "two", true);
            request.SetHeaderByName("X-Test", "ignored", false);
            Check(request.GetHeaderByName("x-test") == "two" && request.Headers["X-Test"] == "two", "request headers");
            request.InitializePostData();
            using var body = request.PostData;
            Check(!body.IsDisposed && !body.IsReadOnly && !body.HasExcludedElements, "mutable post body");
            using var item = body.CreatePostDataElement();
            Check(ReferenceEquals(request.UnWrap(), request.UnWrap().UnWrap()) &&
                ReferenceEquals(body.UnWrap(), body.UnWrap().UnWrap()) &&
                ReferenceEquals(item.UnWrap(), item.UnWrap().UnWrap()), "stable request wrappers");
            var bytes = new byte[] { 0, 1, 255 };
            item.Bytes = bytes;
            Check(!item.IsReadOnly && item.Bytes.SequenceEqual(bytes) && body.AddElement(item) &&
                body.Elements.Count == 1 && body.RemoveElement(item), "binary post element");
            item.SetToEmpty();
            Check(item.Type == PostDataElementType.Empty, "empty post element");
            var path = Path.Combine(Path.GetTempPath(), "fixture.txt");
            item.File = path;
            Check(item.File == path && body.AddElement(item), "file post element");
            body.RemoveElements();
            Check(body.Elements.IsReadOnly && body.Elements.Count == 1 && !body.AddElement(item), "cleared native post body");
            using var replacement = new PostData();
            request.PostData = replacement;
            var observed = request.PostData;
            Check(ReferenceEquals(body, observed) && !body.IsDisposed && observed.Elements.Count == 1,
                "cached request body after assignment");
            body.Dispose();
            Check(body.IsDisposed, "released post body");
            var after = request.PostData;
            Check(ReferenceEquals(after, body) && after.IsDisposed, "disposed body stays cached");
            results.Add("request.wrappers");
            request.Dispose();
            Check(request.IsDisposed, "released request");
            results.Add("request.mutable");
        }

        private static void VerifyWindowInfo(List<string> results)
        {
            using IWindowInfo info = new WindowInfo();
            var native = info.UnWrap();
            Check(ReferenceEquals(native.UnWrap(), native) && !info.WindowlessRenderingEnabled &&
                !info.SharedTextureEnabled && !info.ExternalBeginFrameEnabled, "Window defaults");
            info.X = -5;
            info.Y = 13;
            info.Width = 357;
            info.Height = 219;
            info.Style = 0x12000000;
            info.ExStyle = 0x100;
            info.WindowName = "窗口 title";
            info.ParentWindowHandle = new IntPtr(101);
            info.WindowHandle = new IntPtr(102);
            info.WindowlessRenderingEnabled = true;
            info.SharedTextureEnabled = true;
            info.ExternalBeginFrameEnabled = true;
            info.RuntimeStyle = CefRuntimeStyle.Alloy;
            Check(native.X == -5 && native.Y == 13 && native.Width == 357 && native.Height == 219 &&
                native.Style == 0x12000000 && native.ExStyle == 0x100 && native.WindowName == "窗口 title" &&
                native.ParentWindowHandle == new IntPtr(101) && native.WindowHandle == new IntPtr(102) &&
                native.WindowlessRenderingEnabled && native.SharedTextureEnabled && native.ExternalBeginFrameEnabled &&
                native.RuntimeStyle == CefRuntimeStyle.Alloy, "Window wrapper writes");
            native.WindowlessRenderingEnabled = false;
            Check(!info.WindowlessRenderingEnabled, "Window wrapper readback");
            info.SetAsWindowless(IntPtr.Zero);
            Check(info.WindowlessRenderingEnabled && info.ParentWindowHandle == IntPtr.Zero &&
                info.SharedTextureEnabled && info.ExternalBeginFrameEnabled, "Windowless parent reset");
            results.Add("window.configuration");
        }

        public static List<string> Managed()
        {
            var results = new List<string>();
            VerifySettings(results);
            VerifyWindowInfo(results);
            VerifyDragData(results);
            IBaseTimeConverter time = new BaseTimeConverter();
            var epoch = DateTime.FromFileTimeUtc(0);
            foreach (long micros in new long[] { -1000001, -1, 0, 1, 12345678901234567 })
            {
                var date = epoch.AddTicks(micros * 10);
                Check(time.FromBaseTimeToDateTime(micros).ToUniversalTime() == date, "base time");
                Check(time.FromDateTimeToBaseTime(date.AddTicks(Math.Sign(micros) * 9)) == micros, "microsecond precision");
            }
            Check(time.FromBaseTimeToDateTime(265046774400000000) == DateTime.MaxValue, "upper limit");
            results.Add("time.roundtrip");
            using IBrowserRefCounter counter = new BrowserRefCounter();
            counter.EnableLogging();
            counter.Increment(typeof(IWebBrowser));
            counter.Increment(typeof(IBrowser));
            Check(counter.Count == 2 && !counter.Decrement(typeof(IBrowser)), "two browsers");
            counter.WaitForBrowsersToClose(1);
            Check(counter.Count == 1, "timeout");
            try
            {
                counter.WaitForBrowsersToClose(100, new CancellationToken(true));
                throw new InvalidOperationException("Cancellation ignored");
            }
            catch (OperationCanceledException) { results.Add("counter.cancel"); }
            Check(counter.Decrement(typeof(IWebBrowser)) && counter.Count == 0, "last browser");
            counter.WaitForBrowsersToClose(100, CancellationToken.None);
            Check(counter.GetLog().Contains("Incremented") && counter.GetLog().Contains("Decremented"), "log");
            results.Add("counter.lifecycle");
            return results;
        }

        private static void VerifySettings(List<string> results)
        {
            using IBrowserSettings settings = new BrowserSettings();
            using IBrowserSettings copy = new BrowserSettings(autoDispose: true);
            Check(!settings.AutoDispose && copy.AutoDispose && !settings.IsDisposed, "settings lifetime");
            var native = settings.UnWrap();
            foreach (var property in typeof(IBrowserSettings).GetProperties())
            {
                if (!property.CanWrite) { continue; }
                var type = property.PropertyType;
                object initial = type == typeof(string) ? string.Empty : Activator.CreateInstance(type);
                Check(Equals(initial, property.GetValue(settings)), property.Name + " default");
                object value = type == typeof(string) ? "Fixture 测试" :
                    type == typeof(uint) ? 0xff123456u : type == typeof(int) ? 19 : CefState.Disabled;
                property.SetValue(settings, value);
                Check(Equals(property.GetValue(native), value), property.Name + " write");
                property.SetValue(copy, property.GetValue(settings));
                property.SetValue(settings, initial);
                Check(Equals(property.GetValue(copy), value) && Equals(property.GetValue(settings), initial),
                    property.Name + " independent copy");
            }
            settings.Dispose();
            Check(settings.IsDisposed && !copy.IsDisposed, "independent settings disposal");
            results.Add("settings.lifetime");
            results.Add("settings.roundtrip");
        }

        private sealed class Completion : ICompletionCallback
        {
            internal readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool IsDisposed { get; private set; }
            public void OnComplete() => Done.TrySetResult(true);
            public void Dispose() => IsDisposed = true;
        }

        private sealed class PreferenceObserver : IPreferenceObserver
        {
            internal readonly List<string> Changes = new();
            public void OnPreferenceChanged(string name)
            {
                Check(Cef.CurrentlyOnThread(CefThreadIds.TID_UI), "Preference observer thread");
                Changes.Add(name);
            }
            public void Dispose() { }
        }

        private static async Task ContextAsync(IBrowser browser, List<string> results)
        {
            using var context = browser.GetHost().RequestContext;
            using var shared = new RequestContext(context);
            using var isolated = new RequestContext();
            using var ready = await isolated.GetCookieManagerAsync();
            using var sharedReady = await shared.GetCookieManagerAsync();
            using var current = browser.GetHost().RequestContext;
            Check(context.IsSame(current) && !context.IsSame(isolated) && isolated.IsSame(isolated.UnWrap()) &&
                !isolated.IsGlobal && !isolated.IsDisposed && string.IsNullOrEmpty(isolated.CachePath), "Context identity");
            await CookieFixture.VerifyManagerAsync(isolated, results);
            results.Add("context.identity");
            Check(context.IsSharingWith(shared) && !context.IsSharingWith(isolated), "Context isolation");
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                const string name = "intl.accept_languages";
                Check(context.HasPreference(name) && context.CanSetPreference(name) && !context.HasPreference("fixture.absent"),
                    "Preference availability");
                var initial = context.GetPreference(name);
                const string other = "de-DE";
                Check(isolated.SetPreference(name, other, out _), "Explicit isolated preference");
                Check(initial is string && context.GetAllPreferences(true).Count > 0, "Preference defaults");
                Check(!context.SetPreference(name, 42, out string error) && !string.IsNullOrEmpty(error), "Preference type");
                // Removing the active dictionary language disables spelling even after the list is restored.
                const string spelling = "browser.enable_spellchecking";
                var enabled = context.HasPreference(spelling) ? context.GetPreference(spelling) : null;
                string changed = "fr-CA," + initial;
                var observer = new PreferenceObserver();
                using (context.AddPreferenceObserver(name, observer))
                {
                    Check(context.SetPreference(name, changed, out error), "Preference write " + error);
                    Check(Equals(shared.GetPreference(name), changed) && Equals(other, isolated.GetPreference(name)) &&
                        context.GetAllPreferences(false).Count > 0,
                        $"Shared preference {initial}/{context.GetPreference(name)}/{shared.GetPreference(name)}/{other}/{isolated.GetPreference(name)}");
                }
                Check(!context.SetPreference(name, null, out error) && !string.IsNullOrEmpty(error), "Typed preference rejects null");
                Check(context.SetPreference(name, initial, out error) && Equals(initial, context.GetPreference(name)), "Preference restore " + error);
                Check(enabled == null || Equals(enabled, context.GetPreference(spelling)), "Language probe changed spelling");
                Check(observer.Changes.SequenceEqual(new[] { name }), "Preference observer removal");
                const string site = "https://fixture.invalid/";
                const CefSharp.Enums.ContentSettingTypes type = CefSharp.Enums.ContentSettingTypes.Images;
                var original = context.GetContentSetting(site, site, type);
                isolated.SetContentSetting(site, site, type, original);
                context.SetContentSetting(site, site, type, CefSharp.Enums.ContentSettingValues.Block);
                Check(shared.GetContentSetting(site, site, type) == CefSharp.Enums.ContentSettingValues.Block &&
                    isolated.GetContentSetting(site, site, type) == original, "Site isolation");
                Check(Equals(context.GetWebsiteSetting(site, site, type), (int)CefSharp.Enums.ContentSettingValues.Block), "Website read");
                context.SetWebsiteSetting(site, site, type, (int)original);
                Check(context.GetContentSetting(site, site, type) == original, "Website write");
                context.SetContentSetting(site, site, type, CefSharp.Enums.ContentSettingValues.Default);
                Check(context.GetContentSetting(site, site, type) == original, "Website reset");
            });
            var resolved = await context.ResolveHostAsync(new Uri("http://localhost/")).WaitAsync(TimeSpan.FromSeconds(5));
            Check(resolved.Result == CefErrorCode.None && resolved.ResolvedIpAddresses.Any(ip =>
                System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(ip))), "Loopback resolution");
            foreach (var operation in new Action<ICompletionCallback>[] { isolated.ClearHttpCache, isolated.CloseAllConnections,
                isolated.ClearCertificateExceptions, isolated.ClearHttpAuthCredentials })
            {
                var callback = new Completion();
                operation(callback);
                await callback.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            results.Add("context.preferences");
            results.Add("context.settings");
            results.Add("context.resolve");
            results.Add("context.cleanup");
            ready.Dispose();
            isolated.Dispose();
            Check(isolated.IsDisposed && !context.IsDisposed, "Independent context disposal");
            results.Add("context.dispose");
        }

        public static async Task FramesAsync(IBrowser browser, List<string> results)
        {
            await ContextAsync(browser, results);
            var host = browser.GetHost();
            bool muted = await Cef.UIThreadTaskFactory.StartNew(() => host.IsAudioMuted);
            double zoom = await host.GetZoomLevelAsync();
            try
            {
                host.SetAudioMuted(!muted);
                host.SetZoomLevel(zoom + 1);
                Check(await Cef.UIThreadTaskFactory.StartNew(() => host.IsAudioMuted != muted), "Audio mute change");
                Check(Math.Abs(await host.GetZoomLevelAsync() - zoom - 1) < 0.001, "Asynchronous zoom change");
                Check(await Cef.UIThreadTaskFactory.StartNew(() => Math.Abs(host.GetZoomLevel() - zoom - 1) < 0.001),
                    "CEF UI zoom change");
            }
            finally
            {
                host.SetAudioMuted(muted);
                host.SetZoomLevel(zoom);
            }
            Check(await Cef.UIThreadTaskFactory.StartNew(() => host.IsAudioMuted == muted &&
                Math.Abs(host.GetZoomLevel() - zoom) < 0.001), "Restore mute and zoom");
            results.Add("host.mute");
            results.Add("host.zoom");
            var timeout = TimeSpan.FromSeconds(5);
            using var main = browser.MainFrame;
            using var child = browser.GetFrameByName("script-frame");
            using var parent = child?.Parent;
            using var found = browser.GetFrameByIdentifier(child?.Identifier ?? string.Empty);
            var frames = browser.GetAllFrames();
            try
            {
                var ids = browser.GetFrameIdentifiers();
                Check(browser.IsValid && !browser.IsDisposed && browser.Identifier > 0 && !browser.IsPopup &&
                    browser.HasDocument && browser.GetHost() != null && browser.IsSame(main.Browser), "browser state");
                Check(main.IsMain && main.IsValid && main.Url.StartsWith("http://") && child != null &&
                    !child.IsMain && child.Name == "script-frame" && child.IsValid && !child.IsDisposed &&
                    parent?.Identifier == main.Identifier && found?.Identifier == child.Identifier, "frame identity");
                Check(ids.Count == browser.GetFrameCount() && ids.Count >= 2 && ids.Distinct().Count() == ids.Count &&
                    ids.OrderBy(id => id).SequenceEqual(frames.Select(frame => frame.Identifier).OrderBy(id => id)) &&
                    browser.GetFrameNames().Contains(child.Name), "frame enumeration");
                results.Add("browser.state");
                results.Add("frame.identity");
                results.Add("frame.enumeration");
                var source = new TaskStringVisitor();
                var text = new TaskStringVisitor();
                child.GetSource(source);
                child.GetText(text);
                var html = await source.Task.WaitAsync(timeout);
                Check(html.Contains("window.scope") && html == await child.GetSourceAsync().WaitAsync(timeout) &&
                    await text.Task.WaitAsync(timeout) == await child.GetTextAsync().WaitAsync(timeout), "frame content");
                results.Add("frame.content");
                using var request = child.CreateRequest(true);
                using var empty = child.CreateRequest(false);
                Check(request.PostData != null && empty.PostData == null, "frame request initialization");
                results.Add("frame.request");
                VerifyRequest(empty, results);
                child.ExecuteJavaScriptAsync("window.frameProbe = window.scope + '-probe'", "https://fixture.invalid/frame.js", 1);
                var script = await child.EvaluateScriptAsync("window.frameProbe").WaitAsync(timeout);
                Check(script.Success && script.Result is "child-probe", "frame script target");
                results.Add("frame.script");
                found.Dispose();
                Check(found.IsDisposed && child.IsValid, "independent frame ownership");
                results.Add("frame.disposal");
            }
            finally
            {
                foreach (var frame in frames) { frame.Dispose(); }
            }
        }

        private sealed class Observer : IDevToolsMessageObserver
        {
            internal IRegistration Registration;
            internal int Id;
            internal int Calls;
            internal int Expected;
            internal readonly TaskCompletionSource<bool> Received = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnDevToolsMethodResult(IBrowser browser, int messageId, bool success, Stream result)
            {
                Interlocked.Increment(ref Calls);
                if (messageId != Id) { return; }
                Registration.Dispose();
                try
                {
                    using var json = System.Text.Json.JsonDocument.Parse(result);
                    Received.TrySetResult(success && Cef.CurrentlyOnThread(CefThreadIds.TID_UI) &&
                        json.RootElement.GetProperty("result").GetProperty("value").GetInt32() == Expected);
                }
                catch (Exception error) { Received.TrySetException(error); }
            }

            public bool OnDevToolsMessage(IBrowser browser, Stream message) => false;
            public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters) { }
            public void OnDevToolsAgentAttached(IBrowser browser) { }
            public void OnDevToolsAgentDetached(IBrowser browser) { }
            public void Dispose() { }
        }

        public static async Task RegistrationAsync(IWebBrowser control, List<string> results)
        {
            var browser = control.GetBrowser();
            // Only the observer present at first attachment receives that notification.
            await DevToolsProbe.VerifyAsync(browser, results);
            var size = await control.GetContentSizeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var layout = await control.EvaluateScriptAsync("[document.documentElement.scrollWidth,document.documentElement.scrollHeight].join(',')");
            if (size.Width <= 0 || size.Height <= 0 || layout.Result?.ToString() != $"{size.Width},{size.Height}")
                throw new InvalidOperationException($"Content size {size.Width},{size.Height} vs {layout.Result}");
            results.Add("control.size");
            var host = browser.GetHost();
            using var observer = new Observer();
            var ids = new HashSet<int>();
            async Task Execute(Observer target, int expected)
            {
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    target.Registration = host.AddDevToolsMessageObserver(target);
                    target.Id = host.GetNextDevToolsMessageId();
                    target.Expected = expected;
                    Check(target.Id > 0 && ids.Add(target.Id), "Unique DevTools id");
                    const string method = "Runtime.evaluate";
                    bool accepted = expected switch
                    {
                        2 => host.ExecuteDevToolsMethod(target.Id, method, "{\"expression\":\"1+1\"}") == target.Id,
                        3 => host.ExecuteDevToolsMethod(target.Id, method,
                            new Dictionary<string, object> { ["expression"] = "1+2" }) == target.Id,
                        _ => host.SendDevToolsMessage(System.Text.Json.JsonSerializer.Serialize(
                            new { id = target.Id, method, @params = new { expression = "1+3" } }))
                    };
                    Check(accepted, "DevTools submission");
                });
                Check(await target.Received.Task.WaitAsync(TimeSpan.FromSeconds(5)), "method callback");
            }
            await Execute(observer, 2);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var dictionary = new Observer();
            await Execute(dictionary, 3);
            using var fence = new Observer();
            await Execute(fence, 4);
            Check(observer.Calls == 1 && dictionary.Calls == 1 && fence.Calls == 1, "registration after disposal");
            results.Add("host.protocol");
            results.Add("registration.unregister");
            // Input.insertText attaches DevTools. Run it only after checking the first attachment above.
            await SpellingProbe.VerifyAsync(control, results);
        }

        public sealed class Values : IAccessibilityHandler
        {
            private readonly TaskCompletionSource<IValue> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> moved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private volatile bool trackMovement;

            public void OnAccessibilityLocationChange(IValue value)
            {
                using (value)
                {
                    if (!trackMovement) { return; }
                    try
                    {
                        var data = value.GetObject();
                        if (data is System.Collections.ICollection changes && changes.Count > 0)
                            moved.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
                    }
                    catch (Exception error) { moved.TrySetException(error); }
                }
            }
            public void OnAccessibilityTreeChange(IValue value)
            {
                if (!received.TrySetResult(value)) { value.Dispose(); }
            }

            public async Task VerifyAsync(IWebBrowser view, List<string> results)
            {
                var host = view.GetBrowser().GetHost();
                Check(ReferenceEquals(((IRenderWebBrowser)view).AccessibilityHandler, this), "accessibility handler identity");
                host.SetAccessibilityState(CefState.Enabled);
                using var root = await received.Task.WaitAsync(TimeSpan.FromSeconds(8));
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var kinds = new HashSet<Kind>();
                Check(root.GetObject() is IDictionary<string, object>, "dictionary conversion");
                Visit(root, kinds);
                Check(kinds.Contains(Kind.Dictionary) && kinds.Contains(Kind.List), "nested accessibility values");
                foreach (var kind in kinds) { results.Add("value." + kind); }
                var placed = await view.EvaluateScriptAsPromiseAsync("""
                    const container = document.createElement('div');
                    container.id = 'location-probe';
                    container.style = 'position:fixed;left:10px;top:10px;width:80px;height:80px;overflow:auto';
                    container.innerHTML = '<button>Accessible target</button><div style="height:500px"></div>';
                    document.body.append(container);
                    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
                    return container.offsetHeight;
                    """);
                Check(placed.Result is 80, "accessible target placement");
                trackMovement = true;
                try
                {
                    for (int i = 0; i < 30 && !moved.Task.IsCompleted; i++)
                    {
                        var changed = await view.EvaluateScriptAsync($$"""
                            (() => {
                                const panel=document.getElementById('location-probe');
                                panel.scrollTop={{i * 3}};
                                panel.style.left='{{10 + i * 2}}px';
                                return panel.offsetLeft;
                            })()
                            """);
                        Check(changed.Success, "accessible target movement");
                        await Task.Delay(80);
                    }
                    Check(await moved.Task.WaitAsync(TimeSpan.FromSeconds(2)), "accessibility location callback");
                }
                finally
                {
                    trackMovement = false;
                    await view.EvaluateScriptAsync("document.getElementById('location-probe').remove()");
                    host.SetAccessibilityState(CefState.Disabled);
                }
                results.Add("accessibility.changes");
                root.Dispose();
                try { _ = root.Type; }
                catch (ObjectDisposedException) { results.Add("value.disposed"); return; }
                throw new InvalidOperationException("Value survived disposal");
            }

            private static void Visit(IValue value, HashSet<Kind> kinds)
            {
                using (value)
                {
                    kinds.Add(value.Type);
                    switch (value.Type)
                    {
                        case Kind.Dictionary:
                            var map = value.GetDictionary();
                            if (map != null) { foreach (var child in map.Values) { Visit(child, kinds); } }
                            break;
                        case Kind.List:
                            foreach (var child in value.GetList()) { Visit(child, kinds); }
                            break;
                        case Kind.Bool: Check(Equals(value.GetObject(), value.GetBool()), "bool"); break;
                        case Kind.Double: Check(Equals(value.GetObject(), value.GetDouble()), "double"); break;
                        case Kind.Int:
                            Check(Equals(value.GetObject(), value.GetInt()) && value.GetDictionary() == null, "int and null dictionary");
                            break;
                        case Kind.String: Check(Equals(value.GetObject(), value.GetString()), "string"); break;
                        case Kind.Null: Check(value.GetObject() == null, "null"); break;
                    }
                }
            }
        }
    }
}
