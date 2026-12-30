using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CefSharp.DevTools.Page;
using CefSharp.Internals;
using CefSharp.Wpf;

namespace CefSharp.PInvoke.OfficialFixture
{
    public partial class BrowserWindow : Window
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
        private readonly Dictionary<string, object> result = new Dictionary<string, object>();
        private readonly List<object> samples = new List<object>();
        private readonly string output;

        private BrowserWindow(string output)
        {
            this.output = output;
            InitializeComponent();
        }

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length != 2 || !int.TryParse(args[1], out var iterations) || iterations < 1)
            {
                return 2;
            }

            var output = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(output);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                var window = new BrowserWindow(output);
                window.Loaded += async (sender, e) => app.Shutdown(await window.RunAsync(iterations));
                return app.Run(window);
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(output, "startup-error.txt"), error.ToString());
                return 1;
            }
        }

        private async Task<int> RunAsync(int iterations)
        {
            var initialized = false;
            var exitCode = 1;
            var clock = Stopwatch.StartNew();
            result["samples"] = samples;
            result["mainThreadId"] = Thread.CurrentThread.ManagedThreadId;
            try
            {
                Check((Type)BrowserContainer.Tag == typeof(ChromiumWebBrowser), "WPF XAML type lookup");
                CefSharpSettings.ConcurrentTaskExecution = true;
                result["runtime"] = Environment.Version.ToString();
                CefSharpSettings.ShutdownOnExit = false;
                Cef.EnableWaitForBrowsersToClose();
                using (var settings = new CefSettings
                {
                    RootCachePath = Path.Combine(output, "cache"),
                    CachePath = Path.Combine(output, "cache", "Default"),
                    PersistSessionCookies = true,
                    Locale = "en-US",
                    LogFile = Path.Combine(output, "cef.log")
                })
                {
                    result["helperPath"] = RelativeAsset(settings.BrowserSubprocessPath);
                    result["defaults"] = new
                    {
                        settings.WindowlessRenderingEnabled,
                        settings.MultiThreadedMessageLoop,
                        settings.ExternalMessagePump,
                        settings.RemoteDebuggingPort
                    };
                    // Standalone Windows fixture. https://issues.chromium.org/issues/541310282
                    settings.CefCommandLineArgs.TryGetValue("disable-features", out var disabled);
                    settings.CefCommandLineArgs["disable-features"] = string.Join(",",
                        (disabled ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Union(new[] { "AutofillAiWalletPrivatePasses", "AutofillAmbientAutofill" }));
                    initialized = Cef.Initialize(settings);
                    Check(initialized, "Cef.Initialize returned false");
                }

                result["cef"] = new { Cef.CefSharpVersion, Cef.CefVersion, Cef.CefCommitHash, Cef.ApiVersion, Cef.ApiHashPlatform };
                result["dpi"] = new { ScaleX = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice.M11,
                    ScaleY = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice.M22 };
                var plugin = Assembly.LoadFrom(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "FrozenPlugin.dll"));
                var invokePlugin = plugin.GetType("FrozenPlugin.BrowserCheck", throwOnError: true).GetMethod("Check");
                var page = new Uri(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Fixture.html")).AbsoluteUri;
                var roots = new List<WeakReference>();
                for (var index = 0; index < iterations; index++)
                {
                    var sample = await RunBrowserAsync(page, invokePlugin, index == 0);
                    roots.Add(sample.Root);
                    if (iterations > 1)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                    }

                    using (var process = Process.GetCurrentProcess())
                    {
                        samples.Add(new
                        {
                            iteration = index + 1,
                            sample.FirstPaintMs,
                            sample.NavigationMs,
                            sample.Events,
                            sample.OpenBrowsersAfterClose,
                            elapsedMs = clock.Elapsed.TotalMilliseconds,
                            rssBytes = process.WorkingSet64,
                            cpuMs = process.TotalProcessorTime.TotalMilliseconds,
                            allocatedBytes = GC.GetTotalAllocatedBytes(precise: true),
                            liveBrowserWrappers = roots.Count(root => root.IsAlive)
                        });
                    }
                }

                exitCode = 0;
            }
            catch (Exception error)
            {
                result["error"] = error.ToString();
            }
            finally
            {
                if (initialized)
                {
                    try
                    {
                        Cef.WaitForBrowsersToClose(10000);
                        Cef.Shutdown();
                        result["shutdown"] = true;
                    }
                    catch (Exception error)
                    {
                        result["shutdownError"] = error.ToString();
                        exitCode = 1;
                    }
                }

                result["exitCode"] = exitCode;
                File.WriteAllText(Path.Combine(output, "browser.json"), JsonSerializer.Serialize(result));
            }

            return exitCode;
        }

        private async Task<Sample> RunBrowserAsync(string page, MethodInfo invokePlugin, bool capture)
        {
            var clock = Stopwatch.StartNew();
            var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstPaint = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var browser = new ChromiumWebBrowser("about:blank");
            var root = new WeakReference(browser);
            var events = new List<string>();
            double paintMs;
            double navigationMs;
            try
            {
                browser.IsBrowserInitializedChanged += (sender, args) =>
                {
                    if (browser.IsBrowserInitialized)
                    {
                        initialized.TrySetResult(true);
                    }
                };
                BrowserContainer.Child = browser;
                await Within(initialized.Task, "browser initialize");
                events.Add("initialized");
                // LoadUrlAsync observes the next loading-state transition, including the initial about:blank.
                await Within(browser.WaitForInitialLoadAsync(), "initial blank page");
                browser.Paint += (sender, args) =>
                {
                    if (!args.IsPopup && args.Width > 0 && args.Height > 0)
                    {
                        var offset = (args.Width * (args.Height / 2) + args.Width / 2) * 4;
                        if (Marshal.ReadInt32(args.Buffer, offset) == unchecked((int)0xff2d71b5))
                        {
                            firstPaint.TrySetResult(clock.Elapsed.TotalMilliseconds);
                        }
                    }
                };

                var navigation = await Within(browser.LoadUrlAsync(page), "page navigation");
                Check(navigation.Success, "local navigation failed: " + navigation.ErrorCode);
                navigationMs = clock.Elapsed.TotalMilliseconds;
                events.Add("navigation");
                paintMs = await Within(firstPaint.Task, "WPF rendering");
                events.Add("firstPaintObserved");
                Check((bool)invokePlugin.Invoke(null, new object[] { browser }), "frozen plugin rejected browser identity");

                // Paint and navigation can complete before the renderer announces its main V8 context.
                var contextWait = Stopwatch.StartNew();
                while (!browser.CanExecuteJavascriptInMainFrame)
                {
                    if (contextWait.Elapsed >= TimeSpan.FromSeconds(10))
                    {
                        throw new TimeoutException("The main frame did not announce its V8 context after navigation.");
                    }
                    await Task.Delay(10);
                }
                var js = await Within(browser.EvaluateScriptAsync("JSON.stringify(window.fixtureResult)"), "JS evaluation");
                Check(js.Success && js.Result is string, "JS evaluation failed: " + js.Message);
                const string expected = "{\"name\":\"CefSharp\",\"count\":42,\"ok\":true,\"entries\":[1,null,\"测试\"]}";
                Check((string)js.Result == expected, "JS result mismatch: " + js.Result);
                var jsError = await Within(browser.EvaluateScriptAsync("throw new Error('fixture-js-error')"), "JS error");
                Check(!jsError.Success && jsError.Message.Contains("fixture-js-error"), "JS exception was not reported");
                events.Add("javascript");

                if (capture)
                {
                    using (var tools = browser.GetDevToolsClient())
                    {
                        var screenshot = await Within(tools.Page.CaptureScreenshotAsync(CaptureScreenshotFormat.Png), "screenshot");
                        CheckScreenshot(screenshot.Data);
                        File.WriteAllBytes(Path.Combine(output, "screenshot.png"), screenshot.Data);
                    }

                    result["javascript"] = new { js.Result, exception = jsError.Message };
                    result["plugin"] = invokePlugin.DeclaringType.Assembly.FullName;
                    result["assemblies"] = AppDomain.CurrentDomain.GetAssemblies()
                        .Where(assembly => !assembly.IsDynamic && assembly.GetName().Name.StartsWith("CefSharp", StringComparison.Ordinal))
                        .OrderBy(assembly => assembly.FullName, StringComparer.Ordinal)
                        .Select(assembly => new { assembly.FullName, path = RelativeAsset(assembly.Location) }).ToArray();
                    using (var process = Process.GetCurrentProcess())
                    {
                        result["modules"] = process.Modules.Cast<ProcessModule>()
                            .Where(module => module.FileName.StartsWith(AppDomain.CurrentDomain.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                            .Select(module => RelativeAsset(module.FileName)).OrderBy(path => path, StringComparer.Ordinal).ToArray();
                    }

                    events.Add("screenshot");
                }

                Check(BrowserRefCounter.Instance.Count == 1, "Expected one live browser before disposal.");
            }
            finally
            {
                browser.Dispose();
                BrowserContainer.Child = null;
            }
            events.Add("disposed");
            await Task.Run(() => BrowserRefCounter.Instance.WaitForBrowsersToClose(10000));
            var openBrowsers = BrowserRefCounter.Instance.Count;
            Check(openBrowsers == 0, $"Open browsers after disposal: {openBrowsers}");
            events.Add("browsersClosed");
            return new Sample(paintMs, navigationMs, events, openBrowsers, root);
        }

        private void CheckScreenshot(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            {
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                var scale = PresentationSource.FromVisual(this).CompositionTarget.TransformToDevice;
                var width = (int)Math.Round(BrowserContainer.ActualWidth * scale.M11);
                var height = (int)Math.Round(BrowserContainer.ActualHeight * scale.M22);
                Check(Math.Abs(frame.PixelWidth - width) <= 1 && Math.Abs(frame.PixelHeight - height) <= 1,
                    $"Unexpected PNG dimensions: {frame.PixelWidth}x{frame.PixelHeight}. Expected {width}x{height}.");
                var pixel = new byte[4];
                var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                bitmap.CopyPixels(new Int32Rect(frame.PixelWidth / 2, frame.PixelHeight / 2, 1, 1), pixel, 4, 0);
                Check(pixel.SequenceEqual(new byte[] { 181, 113, 45, 255 }), $"Unexpected PNG pixel: {string.Join(",", pixel)}");
                result["screenshot"] = new { frame.PixelWidth, frame.PixelHeight, rgb = "2d71b5" };
            }
        }

        private static string RelativeAsset(string path)
        {
            var baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            Check(path.StartsWith(baseDirectory, StringComparison.OrdinalIgnoreCase), "Asset outside deployment: " + path);
            return path.Substring(baseDirectory.Length).Replace('\\', '/');
        }

        private static async Task<T> Within<T>(Task<T> task, string operation)
        {
            using (var cancellation = new CancellationTokenSource())
            {
                if (await Task.WhenAny(task, Task.Delay(Timeout, cancellation.Token)) != task)
                {
                    throw new TimeoutException(operation);
                }

                cancellation.Cancel();
                return await task;
            }
        }

        private static void Check(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private sealed class Sample
        {
            public Sample(double firstPaintMs, double navigationMs, List<string> events, int openBrowsersAfterClose, WeakReference root)
            {
                FirstPaintMs = firstPaintMs;
                NavigationMs = navigationMs;
                Events = events;
                OpenBrowsersAfterClose = openBrowsersAfterClose;
                Root = root;
            }

            public double FirstPaintMs { get; }
            public double NavigationMs { get; }
            public List<string> Events { get; }
            public int OpenBrowsersAfterClose { get; }
            public WeakReference Root { get; }
        }
    }
}
