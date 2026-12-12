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
        private static async Task<object> VerifyGuiAsync(Window window, ChromiumWebBrowser browser, string url,
            string output, bool interactive)
        {
            var resized = await ResizeWpfAsync(browser, 256, 192);
            var restored = await ResizeWpfAsync(browser, 320, 240);
            var scale = PresentationSource.FromVisual(window).CompositionTarget.TransformToDevice.M11;
            var renderer = await browser.EvaluateScriptAsync(@"(() => {
                const gl = document.createElement('canvas').getContext('webgl');
                if (!gl) return 'unavailable';
                const info = gl.getExtension('WEBGL_debug_renderer_info');
                return gl.getParameter(info ? info.UNMASKED_RENDERER_WEBGL : gl.RENDERER);
            })()");
            object? wpfReview = null;
            if (interactive)
            {
                window.Activate();
                window.Title = "WPF | Drag window, enter 测试 using IME, then press Enter";
                wpfReview = await ReviewAsync(browser, new WindowInteropHelper(window).Handle);
            }

            using var form = new Forms.Form
            {
                ClientSize = new Size(400, 300), AutoScaleMode = Forms.AutoScaleMode.None,
                Text = "WinForms | Drag window, enter 测试 using IME, then press Enter"
            };
            using var forms = new FormsBrowser(url) { Dock = Forms.DockStyle.Fill };
            var loaded = forms.WaitForInitialLoadAsync();
            form.Controls.Add(forms);
            form.Show();
            await Within(loaded, "WinForms navigation");
            Require((await loaded).Success, "WinForms initial load");
            var host = forms.GetBrowser().GetHost();
            var child = host.GetWindowHandle();
            Require(child != IntPtr.Zero && GetParent(child) == forms.Handle, "WinForms child HWND parent");
            await WaitForSizeAsync(child, form.ClientSize);
            form.ClientSize = new Size(320, 240);
            await WaitForSizeAsync(child, form.ClientSize);
            var size = await CaptureFormsAsync(forms, output);
            forms.Focus();
            host.SetFocus(true);
            Require((await forms.EvaluateScriptAsync(CreateEditor)).Result is true, "WinForms editor focus");
            host.SendKeyEvent(0x100, 'W', 0x110001);
            host.SendKeyEvent(0x102, 'w', 0x110001);
            host.SendKeyEvent(0x101, 'W', unchecked((int)0xc0110001));
            await WaitForValueAsync(forms, "w");
            await forms.EvaluateScriptAsync("editor.remove()");
            var formsReview = interactive ? await ReviewAsync(forms, form.Handle) : null;
            form.Close();
            var timer = Stopwatch.StartNew();
            while (IsWindow(child) && timer.Elapsed < TimeSpan.FromSeconds(5)) { await Task.Delay(20); }
            Require(!IsWindow(child), "WinForms child destroyed");
            return new
            {
                checks = new { resized, restored, winForms = new { size.Width, size.Height, input = "w", closed = true } },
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

        private static async Task<object> ReviewAsync(IWebBrowser browser, IntPtr window)
        {
            Require(GetWindowRect(window, out var start), "initial window position");
            var dpi = GetDpiForWindow(window);
            var editor = await browser.EvaluateScriptAsync(CreateEditor);
            Require(editor.Result is true, "interactive editor");
            await browser.EvaluateScriptAsync("window.done=false; editor.onkeydown=e=>{ if(e.key==='Enter' && !e.isComposing) done=true; };");
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromMinutes(2))
            {
                await Task.Delay(200);
                var state = await browser.EvaluateScriptAsync("done && editor.value==='测试' && events.includes('compositionend')");
                if (state.Result is true && GetWindowRect(window, out var end) &&
                    (start.Left != end.Left || start.Top != end.Top))
                {
                    await browser.EvaluateScriptAsync("editor.remove()");
                    return new { initialDpi = dpi, finalDpi = GetDpiForWindow(window), dx = end.Left - start.Left,
                        dy = end.Top - start.Top, composition = true };
                }
            }
            throw new TimeoutException("Missing window movement, IME composition or confirmation");
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out WinRect bounds);
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);
    }
}
