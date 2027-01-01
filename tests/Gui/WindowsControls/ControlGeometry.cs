using CefSharp;
using CefSharp.Wpf;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using FormsBrowser = CefSharp.WinForms.ChromiumWebBrowser;
using Size = System.Drawing.Size;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private sealed class ChromeLife : CefSharp.Handler.LifeSpanHandler
        {
            internal readonly TaskCompletionSource<int> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void OnBeforeClose(IWebBrowser control, IBrowser browser) => Closed.TrySetResult(browser.Identifier);
        }

        private sealed class ChromeBrowser(string address) : FormsBrowser(address)
        {
            protected override IWindowInfo CreateBrowserWindowInfo(IntPtr handle)
            {
                var info = base.CreateBrowserWindowInfo(handle);
                info.RuntimeStyle = CefRuntimeStyle.Chrome;
                return info;
            }
        }

        private static async Task VerifyChromeCommandAsync(string url)
        {
            using var form = new Forms.Form { ClientSize = new Size(480, 320) };
            var lifetime = new ChromeLife();
            using var view = new ChromeBrowser(url + "?chrome-command=1")
            {
                Dock = Forms.DockStyle.Fill, LifeSpanHandler = lifetime,
                BrowserSettings = new BrowserSettings { ChromeZoomBubble = CefState.Disabled }
            };
            var ready = view.WaitForInitialLoadAsync();
            form.Controls.Add(view);
            form.Show();
            Require((await ready.WaitAsync(TimeSpan.FromSeconds(15))).Success, "Chrome style navigation");
            var host = view.GetBrowser().GetHost();
            double original = await host.GetZoomLevelAsync();
            try
            {
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    int command = Cef.MapChromeCommandNameToId("IDC_ZOOM_PLUS");
                    Require(command > 0 && host.CanExecuteChromeCommand(command), "enabled Chrome zoom command");
                    host.ExecuteChromeCommand(command, WindowOpenDisposition.CurrentTab);
                });
                for (int i = 0; i < 100; i++)
                {
                    if (await host.GetZoomLevelAsync() > original) { return; }
                    await Task.Delay(25);
                }
                throw new TimeoutException("Chrome command did not increase zoom.");
            }
            finally
            {
                host.SetZoomLevel(original);
                Require(Math.Abs(await host.GetZoomLevelAsync() - original) < 0.001, "restore Chrome zoom");
                int id = view.GetBrowser().Identifier;
                host.CloseBrowser(true);
                Require(await lifetime.Closed.Task.WaitAsync(TimeSpan.FromSeconds(8)) == id, "Chrome child closed");
            }
        }

        private sealed class RecreatedBrowser(string address) : FormsBrowser(address)
        {
            internal void RecreateWindow() => RecreateHandle();
        }

        private static async Task<object> VerifyGuiAsync(Window window, ChromiumWebBrowser browser, string url,
            string output, bool interactive, bool official)
        {
            IWpfChromiumWebBrowser control = browser;
            Require(control.Dispatcher == window.Dispatcher && browser.Template != null &&
                browser.Template.FindName(ChromiumWebBrowser.PartImageName, browser) is Image &&
                Equals(browser.GetValue(ChromiumWebBrowser.TitleProperty), control.Title) &&
                Equals(browser.GetValue(ChromiumWebBrowser.AddressProperty), browser.Address),
                "WPF template, dispatcher and dependency properties");
            double increment = control.ZoomLevelIncrement;
            control.ZoomLevelIncrement = 0.5;
            Require(control.ZoomLevelIncrement == 0.5 && control.ZoomInCommand.CanExecute(null), "WPF zoom enabled");
            control.ZoomInCommand.Execute(null);
            Require(control.ZoomLevel == 0.5 && Equals(browser.GetValue(ChromiumWebBrowser.ZoomLevelProperty), 0.5),
                "WPF zoom command updates dependency property");
            control.ZoomResetCommand.Execute(null);
            control.ZoomLevelIncrement = increment;
            Require(control.ZoomLevel == 0 && control.ZoomLevelIncrement == increment, "WPF reset zoom");

            using (var hosted = new CefSharp.Wpf.HwndHost.ChromiumWebBrowser(url + "?hosted=1"))
            {
                var loadedHost = hosted.WaitForInitialLoadAsync();
                var shell = new Window { Owner = window, Width = 240, Height = 180, Content = hosted };
                try
                {
                    shell.Show();
                    await Within(loadedHost, "WPF HwndHost initial navigation");
                    Require((await loadedHost).Success && hosted is CefSharp.Wpf.HwndHost.IWpfWebBrowser &&
                        IsWindow(hosted.GetBrowser().GetHost().GetWindowHandle()), "WPF HwndHost native child");
                }
                finally { shell.Close(); }
            }
            var resized = await ResizeWpfAsync(browser, 256, 192);
            var restored = await ResizeWpfAsync(browser, 320, 240);
            await VerifyPopupIsolationAsync(browser, url, () => ResizeWpfAsync(browser, 256, 192), checkMenu: !official);
            await ResizeWpfAsync(browser, 320, 240);
            var scale = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice.M11;
            var renderer = await browser.EvaluateScriptAsync(@"(() => {
                const gl = document.createElement('canvas').getContext('webgl');
                if (!gl) return 'unavailable';
                const info = gl.getExtension('WEBGL_debug_renderer_info');
                return gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER);
            })()");
            string backend = official ? "官方" : "替换";
            string Prompt(string control, IntPtr handle) =>
                $"{backend} {control} {GetDpiForWindow(handle) * 100 / 96}% ";
            object? wpfReview = null;
            if (interactive)
            {
                window.Activate();
                var handle = new WindowInteropHelper(window).Handle;
                wpfReview = await ReviewAsync(browser, handle, step => window.Title = Prompt("WPF", handle) + step);
                window.Title = "CefSharp Windows controls";
            }

            using var form = new Forms.Form
            {
                ClientSize = new Size(400, 300), AutoScaleMode = Forms.AutoScaleMode.None,
                Text = "CefSharp Windows controls"
            };
            var formsSettings = await SharedOffScreen.SettingsProbe.VerifyAsync(url, async (address, context, options, inspect) =>
            {
                using var host = new Forms.Form { ClientSize = new Size(320, 240) };
                using var view = new FormsBrowser(address, context) { BrowserSettings = options, Dock = Forms.DockStyle.Fill };
                var ready = view.WaitForInitialLoadAsync();
                host.Controls.Add(view);
                host.Show();
                Require((await ready.WaitAsync(TimeSpan.FromSeconds(10))).Success, address);
                await inspect(view);
            });
            var formsContracts = SharedOffScreen.ObjectContracts.Managed();
            await VerifyChromeCommandAsync(url);
            formsContracts.Add("host.chromeZoom");
            await SharedOffScreen.NetworkProbe.VerifyAsync(url, formsContracts, async (context, handler, verify) =>
            {
                using var networkForm = new Forms.Form { ClientSize = new Size(320, 240) };
                using var network = new FormsBrowser("about:blank", context) { RequestHandler = handler, Dock = Forms.DockStyle.Fill };
                var ready = network.WaitForInitialLoadAsync();
                networkForm.Controls.Add(network);
                networkForm.Show();
                await Within(ready, "Network WinForms");
                await verify(network);
            });
            using var forms = new RecreatedBrowser(url) { Dock = Forms.DockStyle.Fill };
            CefSharp.WinForms.IWinFormsWebBrowser publicView = forms;
            Require(!forms.IsHandleCreated && !forms.IsBrowserInitialized, "WinForms delayed creation");
            int initialized = 0, addresses = 0, titles = 0;
            void Initialized(object? sender, EventArgs args) => System.Threading.Interlocked.Increment(ref initialized);
            void Address(object? sender, AddressChangedEventArgs args) => System.Threading.Interlocked.Increment(ref addresses);
            void Title(object? sender, TitleChangedEventArgs args) => System.Threading.Interlocked.Increment(ref titles);
            publicView.IsBrowserInitializedChanged += Initialized;
            publicView.AddressChanged += Address;
            publicView.TitleChanged += Title;
            var loaded = forms.WaitForInitialLoadAsync();
            form.Controls.Add(forms);
            form.Show();
            await Within(loaded, "WinForms navigation");
            Require((await loaded).Success, "WinForms initial load");
            var host = forms.GetBrowser().GetHost();
            await SharedOffScreen.ObjectContracts.ControlAsync(forms, url, formsContracts, windowless: false);
            await SharedOffScreen.RendererProbe.VerifyAsync(forms, formsContracts);
            await SharedOffScreen.ObjectContracts.RegistrationAsync(forms, formsContracts);
            await SharedOffScreen.ObjectContracts.FramesAsync(forms.GetBrowser(), formsContracts);
            await SharedOffScreen.BindingProbe.VerifyAsync(forms, forms.GetBrowser(), formsContracts);
            var child = host.GetWindowHandle();
            Require(child != IntPtr.Zero && GetParent(child) == forms.Handle, "WinForms child HWND parent");
            await WaitForSizeAsync(child, form.ClientSize);
            var adapter = ((CefSharp.Internals.IWebBrowserInternal)forms).BrowserAdapter;
            adapter.Resize(213, 157);
            await WaitForSizeAsync(child, new Size(213, 157));
            adapter.Resize(form.ClientSize.Width, form.ClientSize.Height);
            await WaitForSizeAsync(child, form.ClientSize);
            formsContracts.Add("control.resize");
            // Use an even number of CSS pixels on both sides of the split at 150%.
            form.ClientSize = GetDpiForWindow(form.Handle) == 144 ? new Size(360, 270) : new Size(320, 240);
            await WaitForSizeAsync(child, form.ClientSize);
            var size = await CaptureFormsAsync(forms, output);
            await VerifyNativeWindowAsync(forms);
            formsContracts.Add("forms.accessibility");
            formsContracts.Add("forms.popup");
            forms.Focus();
            host.SetFocus(true);
            Require((await forms.EvaluateScriptAsync(CreateEditor)).Result is true, "WinForms editor focus");
            await VerifyNativeDragAsync(forms, url);
            formsContracts.Add("forms.imageTransfer");
            formsContracts.Add("drag.ole");
            await VerifyShortcutAsync(forms, host);
            formsContracts.Add("input.keyboard");
            double initialZoom = await host.GetZoomLevelAsync();
            host.SetZoomLevel(initialZoom + 1);
            Require(Math.Abs(await host.GetZoomLevelAsync() - initialZoom - 1) < 0.001, "WinForms zoom in");
            host.SetZoomLevel(initialZoom);
            Require(Math.Abs(await host.GetZoomLevelAsync() - initialZoom) < 0.001, "WinForms restore zoom");
            host.SendKeyEvent(0x100, 'W', 0x110001);
            host.SendKeyEvent(0x102, 'w', 0x110001);
            host.SendKeyEvent(0x101, 'W', unchecked((int)0xc0110001));
            await WaitForValueAsync(forms, "w");
            formsContracts.Add("host.winmessage");
            await forms.EvaluateScriptAsync("editor.remove()");
            await VerifyPopupIsolationAsync(forms, url, async () =>
            {
                form.ClientSize = new Size(400, 300);
                await WaitForSizeAsync(child, form.ClientSize);
            });
            Require(initialized == 1 && addresses > 0 && titles > 0 && publicView.CanSelect, "WinForms control events");
            publicView.IsBrowserInitializedChanged -= Initialized;
            publicView.AddressChanged -= Address;
            publicView.TitleChanged -= Title;
            publicView.Select();
            var counts = (initialized, addresses, titles);
            int browserId = forms.GetBrowser().Identifier;
            forms.RecreateWindow();
            Require(IsWindow(child) && GetParent(child) == forms.Handle && forms.GetBrowser().Identifier == browserId,
                "WinForms reparent after handle recreation");
            var navigation = await forms.LoadUrlAsync(url + "?recreated=1").WaitAsync(TimeSpan.FromSeconds(10));
            Require(navigation.Success && counts == (initialized, addresses, titles), "WinForms unsubscribe and navigate");
            Require(!File.Exists(Path.Combine(AppContext.BaseDirectory, "CefSharp.WinForms.Design.dll")) &&
                !File.Exists(Path.Combine(AppContext.BaseDirectory, "System.Windows.Forms.Design.dll")), "No designer dependencies");
            await VerifyToolsWindowAsync(forms);
            formsContracts.Add("host.tools");
            formsContracts.Add("forms.control");
            formsContracts.Add("popup.lifecycle");
            formsContracts.Add("browser.close");
            formsContracts.Sort(StringComparer.Ordinal);
            var formsReview = interactive
                ? await ReviewAsync(forms, form.Handle, step => form.Text = Prompt("WinForms", form.Handle) + step)
                : null;
            form.Close();
            var timer = Stopwatch.StartNew();
            while (IsWindow(child) && timer.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(20); }
            Require(!IsWindow(child), "WinForms child destroyed");
            return new
            {
                formsSettings,
                checks = new { formsContracts, resized, restored, winForms = new { size.Width, size.Height, input = "w", closed = true }, browserPopups = true },
                dpi = 96 * scale, rendering = "WPF CPU OSR and WinForms HWND", webgl = renderer.Result,
                wpfReview, formsReview
            };
        }

        private static async Task<Size> CaptureFormsAsync(FormsBrowser browser, string output)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(8))
            {
                var data = await browser.CaptureScreenshotAsync();
                using var stream = new MemoryStream(data);
                using var bitmap = new System.Drawing.Bitmap(stream);
                if (bitmap.Size == browser.ClientSize &&
                    (bitmap.GetPixel(bitmap.Width / 2 - 1, bitmap.Height / 2).ToArgb() & 0xffffff) == Left &&
                    (bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2).ToArgb() & 0xffffff) == Right)
                {
                    File.WriteAllBytes(Path.Combine(output, "winforms.png"), data);
                    return bitmap.Size;
                }
                await Task.Delay(50);
            }
            throw new TimeoutException("WinForms screenshot size or center boundary");
        }

        private static async Task<object> ResizeWpfAsync(ChromiumWebBrowser browser, int width, int height)
        {
            browser.Width = width;
            browser.Height = height;
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(8))
            {
                await browser.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var view = browser.Template?.FindName(ChromiumWebBrowser.PartImageName, browser) as Image;
                double scale = PresentationSource.FromVisual(browser).CompositionTarget.TransformToDevice.M11;
                if (view?.Source is BitmapSource bitmap && bitmap.PixelWidth == Math.Round(width * scale) &&
                    bitmap.PixelHeight == Math.Round(height * scale) &&
                    BitmapPixel(bitmap, bitmap.PixelWidth / 2 - 1) == Left &&
                    BitmapPixel(bitmap, bitmap.PixelWidth / 2) == Right)
                {
                    return new { bitmap.PixelWidth, bitmap.PixelHeight };
                }
                await Task.Delay(30);
            }
            throw new TimeoutException($"WPF size and color boundary at {width}×{height}");
        }

        private static async Task WaitForSizeAsync(IntPtr child, Size size)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (GetClientRect(child, out var bounds) && bounds.Right == size.Width && bounds.Bottom == size.Height) { return; }
                await Task.Delay(25);
            }
            throw new TimeoutException($"WinForms client size {size}");
        }

        private static async Task<object> ReviewAsync(IWebBrowser browser, IntPtr window, Action<string> prompt)
        {
            Require(GetWindowRect(window, out var start), "initial window position");
            var dpi = GetDpiForWindow(window);
            var editor = await browser.EvaluateScriptAsync(CreateEditor);
            Require(editor.Result is true, "interactive editor");
            var ready = await browser.EvaluateScriptAsync(@"
                window.done = false;
                window.firstComposition = null;
                editor.addEventListener('compositionupdate', e => {
                    if (e.data) firstComposition ??= e.data !== '测试';
                });
                editor.onkeydown = e => {
                    if (e.key === 'Enter' && !e.isComposing && editor.value === '测试') done = true;
                };
                true");
            Require(ready.Success, "interactive confirmation handler");
            string? pending = null;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromMinutes(2))
            {
                await Task.Delay(200);
                var state = await browser.EvaluateScriptAsync(@"
                    !events.includes('compositionstart') ? '中文输入测试' :
                    events.lastIndexOf('compositionend') < events.lastIndexOf('compositionstart') ? '选词上屏' :
                    editor.value !== '测试' ? '输入测试' : !done ? '按回车' : ''");
                Require(state.Success && state.Result is string, "interactive status");
                Require(GetWindowRect(window, out var end), "current window position");
                var step = start.Left == end.Left && start.Top == end.Top ? "拖动窗口" : (string)state.Result;
                if (step != pending)
                {
                    pending = step;
                    Trace.TraceInformation($"Desktop review at {dpi} DPI, next step [{step}]");
                    prompt(step);
                }
                if (step.Length == 0)
                {
                    var events = await browser.EvaluateScriptAsync("events.filter(e => e.startsWith('composition')).join(',')");
                    Require(events.Success && events.Result is string, "composition event history");
                    if (browser is InputBrowser)
                    {
                        // A commit alone can produce compositionstart/end even when Pinyin
                        // never delivered the preedit text needed for candidate placement.
                        var preedit = await browser.EvaluateScriptAsync("firstComposition");
                        Require(preedit.Result is true, "WPF preedit before commit on the first editor focus");
                    }
                    var text = await browser.EvaluateScriptAsync("editor.value");
                    Require(Equals(text.Result, "测试"), "committed IME text");
                    await browser.EvaluateScriptAsync("editor.remove()");
                    return new
                    {
                        initialDpi = dpi, finalDpi = GetDpiForWindow(window), dx = end.Left - start.Left,
                        dy = end.Top - start.Top, composition = true, events = events.Result, text = text.Result
                    };
                }
            }
            throw new TimeoutException($"Desktop review timed out waiting for {pending} at {dpi} DPI");
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out WinRect bounds);
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);
    }
}
