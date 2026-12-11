using CefSharp;
using CefSharp.Wpf;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static class Program
    {
        private const int Left = 0xDB3412;
        private const int Right = 0x2468BC;

        [STAThread]
        private static int Main(string[] args)
        {
            string url = args[0];
            string output = args[1];
            int exit = 1;
            using var trace = new TextWriterTraceListener(Path.Combine(output, "runtime.log"));
            Trace.Listeners.Add(trace);
            Trace.AutoFlush = true;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var report = new Dictionary<string, object> { ["ownerThread"] = GetCurrentThreadId() };
            var window = new Window { Width = 360, Height = 300, Title = "CefSharp WPF CPU rendering" };
            window.Loaded += async (_, _) =>
            {
                try
                {
                    await VerifyAsync(window, url, output, report);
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
                            Cef.Shutdown();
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
                    File.WriteAllText(Path.Combine(output, "browser.json"), new JavaScriptSerializer().Serialize(report));
                    app.Shutdown(exit);
                }
            };
            return app.Run(window);
        }

        private static async Task VerifyAsync(Window window, string url, string output, IDictionary<string, object> report)
        {
            CefSharpSettings.WcfEnabled = false;
            CefSharpSettings.ShutdownOnExit = false;
            using (var settings = new CefSettings
            {
                RootCachePath = Path.Combine(output, "profile"),
                LogFile = Path.Combine(output, "cef.log")
            })
            {
                Require(Cef.Initialize(settings), "Cef.Initialize");
            }

            var painted = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var browser = new ChromiumWebBrowser(url) { Width = 320, Height = 240 };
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
                if (frame.Frame.IsMain && frame.Url == url) { loaded.TrySetResult(frame.HttpStatusCode); }
            };
            window.Content = browser;
            await Within(Task.WhenAll(painted.Task, loaded.Task), "official WPF navigation and OnPaint");
            Require(await loaded.Task == 200 && browser.IsBrowserInitialized, "navigation status and browser initialization");
            report["cefUiThread"] = await painted.Task;
            Require((uint)report["cefUiThread"] != (uint)report["ownerThread"], "CEF UI thread must differ from the WPF STA");
            report["browserId"] = browser.GetBrowser().Identifier;
            report["url"] = url;

            var bitmap = await WaitForVisualAsync(browser);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var picture = File.Create(Path.Combine(output, "wpf.png"))) { png.Save(picture); }

            var runtime = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "CefSharp.Core.Runtime");
            using var sha = SHA256.Create();
            using var dll = File.OpenRead(runtime.Location);
            report["runtime"] = new { runtime.FullName, runtime.Location, sha256 = BitConverter.ToString(sha.ComputeHash(dll)).Replace("-", "") };
            File.WriteAllText(Path.Combine(output, "ready.json"), new JavaScriptSerializer().Serialize(report));
            await Within(WaitForFileAsync(Path.Combine(output, "processes-inspected")), "helper process inspection");
            window.Content = null;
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
        private static async Task<BitmapSource> WaitForVisualAsync(ChromiumWebBrowser browser)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                await browser.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var image = browser.Template?.FindName(ChromiumWebBrowser.PartImageName, browser) as Image;
                if (image?.Source is BitmapSource bitmap && bitmap.PixelWidth >= 320 && bitmap.PixelHeight >= 240 &&
                    BitmapPixel(bitmap, bitmap.PixelWidth / 4) == Left && BitmapPixel(bitmap, bitmap.PixelWidth * 3 / 4) == Right)
                {
                    return bitmap;
                }
                await Task.Delay(50);
            }
            throw new InvalidOperationException("The WPF image source did not display the expected pixels.");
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
    }
}
