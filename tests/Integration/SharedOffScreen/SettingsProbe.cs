using CefSharp;
using CefSharp.DevTools;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static class SettingsProbe
    {
        public delegate Task RunBrowser(string address, RequestContext context, BrowserSettings settings, Func<IWebBrowser, Task> inspect);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public static async Task<object> VerifyAsync(string url, RunBrowser run)
        {
            string control = null;
            var observations = new Dictionary<string, object>();
            async Task Inspect(string path, BrowserSettings settings, Func<IWebBrowser, Task> inspect)
            {
                using var context = new RequestContext();
                using (settings)
                {
                    await run(new Uri(new Uri(url), path).AbsoluteUri, context, settings, async view =>
                    {
                        control ??= view.GetType().FullName;
                        if (view.GetType().FullName != control) throw new InvalidOperationException("Mixed control evidence");
                        if (settings.Javascript != CefState.Disabled)
                            await BrowserScenario.WaitForScriptContextAsync(view);
                        await inspect(view);
                    });
                }
            }

            int? scale = null;
            async Task<object> Font(int size)
            {
                var settings = new BrowserSettings { DefaultFontSize = size };
                var requested = settings.DefaultFontSize;
                int[] metrics = null;
                int preference = 0, changed = 0;
                await Inspect("/settings-font", settings, async view =>
                {
                    metrics = await Read<int[]>(view, """
                        [document.compatMode === 'CSS1Compat' ? 1 : 0, parseInt(getComputedStyle(sample).fontSize),
                         sample.offsetWidth, control.offsetWidth, Math.round(devicePixelRatio * 100)]
                        """);
                    if (metrics[0] != 1 || metrics[1] != 16 || metrics[2] != metrics[1] * 10 ||
                        metrics[3] != 310 || requested != size)
                        throw new InvalidOperationException("Default font metrics " + string.Join(",", metrics));
                    scale ??= metrics[4];
                    if (scale != metrics[4]) throw new InvalidOperationException("Font scale changed");
                    using var context = view.GetBrowser().GetHost().RequestContext;
                    preference = await Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        const string key = "webkit.webprefs.default_font_size";
                        var before = context.GetPreference(key);
                        if (!context.SetPreference(key, 27, out var error)) throw new InvalidOperationException(key + error);
                        return (int)before;
                    });
                    if (!(await view.LoadUrlAsync(view.Address + "?preference").WaitAsync(Timeout)).Success)
                        throw new InvalidOperationException("Preference reload");
                    changed = await Read<int>(view, "sample.offsetWidth");
                    if (preference != 16 || changed != 270)
                        throw new InvalidOperationException($"Font preference control {preference}/{changed}");
                });
                return new { requested, metrics, preference, changed };
            }
            observations["DefaultFontSize"] = new[] { await Font(0), await Font(23) };
            async Task Pair(string name, object first, object second, string path,
                Func<IWebBrowser, Task<object>> measure, Action<BrowserSettings> prepare = null)
            {
                var property = typeof(IBrowserSettings).GetProperty(name);
                var samples = new List<object>();
                foreach (var value in new[] { first, second })
                {
                    var settings = new BrowserSettings();
                    prepare?.Invoke(settings);
                    property.SetValue(settings, value);
                    if (!Equals(property.GetValue(settings), value)) throw new InvalidOperationException(name);
                    await Inspect(path, settings, async view =>
                    {
                        try { samples.Add(new { input = value.ToString(), result = await measure(view) }); }
                        catch (Exception error) { throw new InvalidOperationException($"{name}={value}", error); }
                    });
                }
                observations.Add(name, samples);
            }

            var proportional = OperatingSystem.IsLinux() ? "DejaVu Sans" : "Arial";
            var mono = OperatingSystem.IsLinux() ? "DejaVu Sans Mono" : "Courier New";
            foreach (var (name, family) in new[] { ("Standard", "initial"), ("Fixed", "monospace"),
                ("Serif", "serif"), ("SansSerif", "sans-serif"), ("Cursive", "cursive"), ("Fantasy", "fantasy") })
            {
                await Pair(name + "FontFamily", proportional, mono, "/settings-font", async view =>
                {
                    var widths = await Read<int[]>(view, $$"""
                        (() => {
                          const span = document.createElement('span');
                          document.body.append(span);
                          span.style.fontSize = '32px';
                          span.textContent = 'WWWWWWiiii';
                          return ['{{family}}', '{{proportional}}', '{{mono}}'].map(font => {
                            span.style.fontFamily = font;
                            return span.offsetWidth;
                          });
                        })()
                        """);
                    if (widths[0] <= 0 || widths[1] == widths[2])
                        throw new InvalidOperationException("Indistinguishable glyph controls");
                    return widths;
                });
            }
            foreach (var (name, style) in new[] { ("DefaultFixedFontSize", "font-family:monospace"),
                ("MinimumFontSize", "font-size:5px"), ("MinimumLogicalFontSize", "font-size:40%") })
            {
                await Pair(name, 0, 23, "/settings-font", async view =>
                {
                    var sizes = await Read<int[]>(view, $$"""
                        (() => {
                          sample.style.cssText += ';{{style}};width:10em';
                          return [Math.round(parseFloat(getComputedStyle(sample).fontSize) * 10),
                                  sample.offsetWidth, control.offsetWidth];
                        })()
                        """);
                    if (sizes[0] <= 0 || sizes[1] <= 0 || sizes[2] != 310) throw new InvalidOperationException(name);
                    return sizes;
                });
            }
            await Pair("DefaultEncoding", "windows-1252", "UTF-8", "/settings-encoding", async view =>
            {
                var text = await Read<string[]>(view, """
                    [document.characterSet, document.body.textContent,
                     ...['windows-1252','utf-8'].map(e => new TextDecoder(e).decode(new Uint8Array([195,169])))]
                    """);
                if (text[1] != "caf" + text[text[0] == "UTF-8" ? 3 : 2] || text[2] == text[3])
                    throw new InvalidOperationException("Encoding controls");
                return text;
            });
            await Pair("Javascript", CefState.Enabled, CefState.Disabled, "/settings-page", async view =>
            {
                using var frame = view.GetBrowser().MainFrame;
                return (await frame.GetTextAsync().WaitAsync(Timeout)).Trim();
            });
            foreach (var name in new[] { "ImageLoading", "RemoteFonts" })
            {
                await Pair(name, CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
                {
                    // Observe the request independently of font parsing or image decoding.
                    var key = Guid.NewGuid().ToString("N");
                    var script = name == "ImageLoading"
                        ? "const img = new Image(); img.src = url; await img.decode().catch(() => {});"
                        : "await new FontFace('fixture', 'url(' + url + ')').load().catch(() => {});";
                    var response = await view.EvaluateScriptAsPromiseAsync($$"""
                        const url = '/frame-image?{{key}}';
                        await Promise.race([(async () => { {{script}} })(), new Promise(resolve => setTimeout(resolve, 600))]);
                        const count = () => fetch('/frame-image-count?{{key}}').then(r => r.text());
                        const observed = await count();
                        await fetch(url);
                        return observed + '/' + await count();
                        """, Timeout);
                    if (!response.Success || response.Result is not ("0/1" or "1/1"))
                        throw new InvalidOperationException(response.Message + " " + response.Result);
                    return response.Result;
                });
            }
            await Pair("JavascriptCloseWindows", CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
            {
                var close = new CloseHandler();
                view.LifeSpanHandler = close;
                if (!(await view.LoadUrlAsync(view.Address + "?second").WaitAsync(Timeout)).Success)
                    throw new InvalidOperationException("Second history entry");
                if (!await Read<bool>(view, "(() => { setTimeout(() => window.close(), 50); return history.length === 2; })()"))
                    throw new InvalidOperationException("Expected two history entries");
                var closed = close.Closed.Task;
                if (await Task.WhenAny(closed, Task.Delay(800)) == closed) return "script";
                if (await Read<bool>(view, "window.closed")) return "window.closed";
                view.GetBrowser().GetHost().CloseBrowser(true);
                await closed.WaitAsync(Timeout);
                return "host";
            });
            foreach (var permission in new[] { "JavascriptAccessClipboard", "JavascriptDomPaste" })
            {
                await Pair(permission, CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
                {
                    var host = view.GetBrowser().GetHost();
                    await Cef.UIThreadTaskFactory.StartNew(() => host.SetFocus(true));
                    // Cancel before insertion. Neither read clipboard data nor replace the user's clipboard.
                    var script = await Read<bool[]>(view, """
                        (() => {
                          document.body.innerHTML = '<textarea></textarea>';
                          document.querySelector('textarea').focus();
                          window.pastes = 0;
                          document.onpaste = e => { e.preventDefault(); if (e.isTrusted) pastes++; };
                          const ok = document.execCommand('paste');
                          window.beforeHost = pastes;
                          return [ok, pastes === 1];
                        })()
                        """);
                    using var frame = view.GetBrowser().MainFrame;
                    frame.Paste();
                    var control = await view.EvaluateScriptAsPromiseAsync("""
                        for (let i = 0; i < 100 && window.pastes === window.beforeHost; i++) await new Promise(r => setTimeout(r, 20));
                        return window.pastes;
                        """, Timeout);
                    if (!control.Success || !Equals(control.Result, script[1] ? 2 : 1))
                        throw new InvalidOperationException("Missing host paste event");
                    return new { script, total = control.Result };
                }, settings =>
                {
                    settings.JavascriptAccessClipboard = CefState.Enabled;
                    settings.JavascriptDomPaste = CefState.Enabled;
                });
            }
            await Pair("ImageShrinkStandaloneToFit", CefState.Enabled, CefState.Disabled, "/settings-image", async view =>
            {
                return await Read<int[]>(view, """
                    (() => {
                      const img = document.images[0];
                      const before = img.width;
                      img.click();
                      return [img.naturalWidth, before, innerWidth, img.width];
                    })()
                    """);
            });
            await Pair("TabToLinks", CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
            {
                await Cef.UIThreadTaskFactory.StartNew(() => view.GetBrowser().GetHost().SetFocus(true));
                using var tools = view.GetBrowser().GetDevToolsClient();
                await tools.ExecuteDevToolsMethodAsync("Emulation.setFocusEmulationEnabled",
                    new Dictionary<string, object> { ["enabled"] = true }).WaitAsync(Timeout);
                var start = await Read<string>(view, """
                    (() => {
                      document.body.innerHTML = '<input id="first"><a href="#" id="link">Link</a><input id="last">';
                      window.tabEvents = 0;
                      document.addEventListener('keydown', e => {
                        if (e.isTrusted && e.key === 'Tab') tabEvents++;
                      });
                      first.focus();
                      return document.activeElement.id;
                    })()
                    """);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var ready = await view.EvaluateScriptAsPromiseAsync("""
                        await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
                        return document.hasFocus() && document.activeElement === first && tabEvents === 0;
                        """, Timeout);
                    if (ready.Result is not true) throw new InvalidOperationException("Tab focus precondition");
                    foreach (var type in new[] { "rawKeyDown", "keyUp" })
                    {
                        await tools.ExecuteDevToolsMethodAsync("Input.dispatchKeyEvent", new Dictionary<string, object>
                        {
                            ["type"] = type, ["key"] = "Tab", ["code"] = "Tab", ["windowsVirtualKeyCode"] = 9
                        }).WaitAsync(Timeout);
                    }
                    var events = await view.EvaluateScriptAsPromiseAsync("""
                        for (let i = 0; i < 50 && tabEvents === 0; i++) await new Promise(r => setTimeout(r, 20));
                        return tabEvents;
                        """, Timeout);
                    if (events.Result is 1)
                        return new[] { start, await Read<string>(view, "document.activeElement.id") };
                    if (events.Result is not 0) throw new InvalidOperationException("Unexpected Tab count");
                }
                throw new InvalidOperationException("Tab key was not delivered");
            });
            await Pair("TextAreaResize", CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
            {
                var before = await Read<int[]>(view, """
                    (() => {
                      document.body.innerHTML = '<textarea id="area" style="position:absolute;left:0;top:0;width:120px;height:60px"></textarea>';
                      return [area.offsetWidth, area.offsetHeight];
                    })()
                    """);
                using var tools = view.GetBrowser().GetDevToolsClient();
                await tools.ExecuteDevToolsMethodAsync("Emulation.setFocusEmulationEnabled",
                    new Dictionary<string, object> { ["enabled"] = true }).WaitAsync(Timeout);
                var painted = await view.EvaluateScriptAsPromiseAsync("""
                    await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
                    return true;
                    """, Timeout);
                if (painted.Result is not true) throw new InvalidOperationException("Resize layout");
                foreach (var (type, delta) in new[] { ("mouseMoved", -1), ("mousePressed", 0), ("mouseMoved", 15), ("mouseMoved", 30), ("mouseReleased", 30) })
                {
                    await tools.ExecuteDevToolsMethodAsync("Input.dispatchMouseEvent", new Dictionary<string, object>
                    {
                        ["type"] = type, ["x"] = before[0] - 4 + delta, ["y"] = before[1] - 4 + delta,
                        ["button"] = "left", ["buttons"] = type == "mouseReleased" || delta < 0 ? 0 : 1, ["clickCount"] = 1
                    }).WaitAsync(Timeout);
                }
                return new { before, after = await Read<int[]>(view, "[area.offsetWidth, area.offsetHeight]") };
            });
            await Pair("LocalStorage", CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
                await Read<string>(view, """
                    (() => {
                      try {
                        if (!window.localStorage) return 'blocked';
                        localStorage.setItem('probe','stored');
                        return localStorage.getItem('probe');
                      } catch (e) { if (e.name === 'SecurityError') return 'blocked'; throw e; }
                    })()
                    """));
            await Pair("Databases", CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
            {
                var result = await view.EvaluateScriptAsPromiseAsync("""
                    const request = operation => new Promise((resolve,reject) => {
                      operation.onsuccess = () => resolve(operation.result);
                      operation.onerror = () => reject(operation.error);
                    });
                    const open = indexedDB.open('probe',1);
                    open.onupgradeneeded = () => open.result.createObjectStore('items');
                    const db = await request(open);
                    try {
                      const store = mode => db.transaction('items',mode).objectStore('items');
                      await request(store('readwrite').put('stored',1));
                      return typeof window.openDatabase + '/' + await request(store('readonly').get(1));
                    } finally { db.close(); }
                    """, Timeout);
                if (!result.Success) throw new InvalidOperationException(result.Message);
                return result.Result;
            });
            await Pair("WebGl", CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
                await Read<string>(view, """
                    (() => {
                      const gl = document.createElement('canvas').getContext('webgl');
                      if (!gl) return 'unavailable';
                      gl.clearColor(0,1,0,1);
                      gl.clear(gl.COLOR_BUFFER_BIT);
                      const data = new Uint8Array(4);
                      gl.readPixels(0,0,1,1,gl.RGBA,gl.UNSIGNED_BYTE,data);
                      return data.join(',');
                    })()
                    """));
            await Pair("BackgroundColor", 0xff275c94u, 0xffa94625u, "/settings-font", async view =>
            {
                await Read<bool>(view, "(document.body.replaceChildren(), true)");
                var clip = new CefSharp.DevTools.Page.Viewport { X = 0, Y = 0, Width = 8, Height = 8, Scale = 1 };
                using var tools = view.GetBrowser().GetDevToolsClient();
                var bytes = (await tools.Page.CaptureScreenshotAsync(CefSharp.DevTools.Page.CaptureScreenshotFormat.Png, clip: clip).WaitAsync(Timeout)).Data;
                return Convert.ToBase64String(bytes);
            });
            await Pair("WindowlessFrameRate", 5, 30, "/settings-font", async view =>
            {
                var host = view.GetBrowser().GetHost();
                var rate = await Cef.UIThreadTaskFactory.StartNew(() => host.WindowlessFrameRate);
                var timing = await view.EvaluateScriptAsPromiseAsync("""
                    // A newly shown HWND can deliver two initial callbacks with the same frame timestamp.
                    await new Promise(requestAnimationFrame);
                    await new Promise(requestAnimationFrame);
                    const frames = [];
                    for (let i = 0; i < 7; i++) {
                      document.body.style.background = i % 2 ? 'red' : 'blue';
                      frames.push(await new Promise(requestAnimationFrame));
                    }
                    return JSON.stringify(frames.map(t => Math.round(t - frames[0])));
                    """, Timeout);
                if (timing.Result is not string times) throw new InvalidOperationException("Missing animation frames");
                return new { rate, windowless = host.WindowRenderingDisabled, times = JsonSerializer.Deserialize<int[]>(times) };
            });
            foreach (var name in new[] { "ChromeStatusBubble", "ChromeZoomBubble" })
            {
                await Pair(name, CefState.Enabled, CefState.Disabled, "/settings-font", async view =>
                {
                    var host = view.GetBrowser().GetHost();
                    var handle = await Cef.UIThreadTaskFactory.StartNew(() => host.GetWindowHandle());
                    var command = await Cef.UIThreadTaskFactory.StartNew(() =>
                        host.CanExecuteChromeCommand(Cef.MapChromeCommandNameToId("IDC_ZOOM_PLUS")));
                    var before = VisibleWindows();
                    bool status = false;
                    bool hover = false;
                    double zoom = 0;
                    if (name == "ChromeStatusBubble")
                    {
                        var display = new LinkDisplay();
                        view.DisplayHandler = display;
                        await Read<bool>(view, """
                            (() => {
                              document.body.innerHTML = '<a href="/status-probe" style="position:fixed;inset:0">hover</a>';
                              return document.querySelector('a').offsetWidth > 0;
                            })()
                            """);
                        using var tools = view.GetBrowser().GetDevToolsClient();
                        for (int i = 0; i < 8 && !display.Status.Task.IsCompleted; i++)
                        {
                            await Task.Delay(70);
                            await tools.ExecuteDevToolsMethodAsync("Input.dispatchMouseEvent", new Dictionary<string, object>
                            {
                                ["type"] = "mouseMoved", ["x"] = 30 + i, ["y"] = 30
                            }).WaitAsync(Timeout);
                        }
                        status = display.Status.Task.IsCompleted;
                        hover = await Read<bool>(view, "document.querySelector('a').matches(':hover')");
                        if (!status && !hover)
                            throw new InvalidOperationException("Missing hover");
                    }
                    else
                    {
                        var initial = await host.GetZoomLevelAsync();
                        host.SetZoomLevel(initial + 1);
                        zoom = await host.GetZoomLevelAsync() - initial;
                        if (Math.Abs(zoom - 1) > 0.001)
                            throw new InvalidOperationException("Zoom change");
                    }
                    var added = new HashSet<IntPtr>();
                    for (int i = 0; i < 8; i++)
                    {
                        await Task.Delay(50);
                        added.UnionWith(VisibleWindows());
                    }
                    added.ExceptWith(before);
                    return new { windowless = host.WindowRenderingDisabled, handle = handle != IntPtr.Zero,
                        command, status, hover, zoom, windows = before.Count, added = added.Count };
                });
            }
            return new { control, rid = RuntimeInformation.RuntimeIdentifier, observations };
        }

        private sealed class LinkDisplay : CefSharp.Handler.DisplayHandler
        {
            internal readonly TaskCompletionSource<bool> Status = new(TaskCreationOptions.RunContinuationsAsynchronously);
            protected override void OnStatusMessage(IWebBrowser control, StatusMessageEventArgs args)
            {
                if (args.Value?.EndsWith("/status-probe", StringComparison.Ordinal) == true) Status.TrySetResult(true);
            }
        }

        private delegate bool Visit(IntPtr window, IntPtr data);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(Visit callback, IntPtr data);
        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, Visit callback, IntPtr data);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);

        private static HashSet<IntPtr> VisibleWindows()
        {
            var result = new HashSet<IntPtr>();
            if (!OperatingSystem.IsWindows()) return result;
            bool Collect(IntPtr window, IntPtr data)
            {
                GetWindowThreadProcessId(window, out var process);
                if (process == Environment.ProcessId && IsWindowVisible(window)) result.Add(window);
                return true;
            }
            EnumWindows((window, data) =>
            {
                Collect(window, data);
                if (result.Contains(window)) EnumChildWindows(window, Collect, data);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        private sealed class CloseHandler : CefSharp.Handler.LifeSpanHandler
        {
            internal readonly TaskCompletionSource<bool> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            protected override bool DoClose(IWebBrowser control, IBrowser browser)
            {
                Closed.TrySetResult(true);
                return false;
            }
            protected override void OnBeforeClose(IWebBrowser control, IBrowser browser) => Closed.TrySetResult(true);
        }

        private static async Task<T> Read<T>(IWebBrowser view, string expression)
        {
            await BrowserScenario.WaitForScriptContextAsync(view);
            var result = await view.EvaluateScriptAsync("JSON.stringify(" + expression + ")", timeout: Timeout);
            if (!result.Success || result.Result is not string json)
                throw new InvalidOperationException(expression + ": " + result.Message);
            return JsonSerializer.Deserialize<T>(json);
        }
    }
}
