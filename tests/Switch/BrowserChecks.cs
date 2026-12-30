using CefSharp.Handler;
using CefSharp.Internals;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Text.Json;

namespace CefSharp.PInvoke.Switch
{
    internal static partial class Program
    {
        private static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string Page = new Uri(Path.Combine(Root, "Fixture.html")).AbsoluteUri;
        private static readonly Dictionary<string, object> Report = new Dictionary<string, object>();
        private static readonly List<string> Events = new List<string>();
        private static readonly Size View = new Size(320, 240);
        private static string output;

        [STAThread]
        private static int Main(string[] args)
        {
            output = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(output);
            var initialized = false;
            var code = 1;
            try
            {
                Report["runtime"] = Environment.Version.ToString();
                CefSharpSettings.ShutdownOnExit = false;
                Cef.EnableWaitForBrowsersToClose();
                using (var settings = CreateSettings())
                {
                    settings.RootCachePath = Path.Combine(output, "cache");
                    settings.LogFile = Path.Combine(output, "cef.log");
                    settings.Locale = "en-US";
                    Report["helperPath"] = Relative(settings.BrowserSubprocessPath);
                    Report["defaults"] = new { settings.WindowlessRenderingEnabled, settings.MultiThreadedMessageLoop,
                        settings.ExternalMessagePump, settings.RemoteDebuggingPort };
                    // Standalone Windows fixture. https://issues.chromium.org/issues/541310282
                    settings.CefCommandLineArgs.TryGetValue("disable-features", out var disabled);
                    settings.CefCommandLineArgs["disable-features"] = string.Join(",",
                        (disabled ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Union(new[] { "AutofillAiWalletPrivatePasses", "AutofillAmbientAutofill" }));
                    initialized = Cef.Initialize(settings);
                    Require(initialized, "Initialize");
                }
                Report["cef"] = new { Cef.CefSharpVersion, Cef.CefVersion, Cef.CefCommitHash, Cef.ApiVersion, Cef.ApiHashPlatform };
                RunHost();
                Events.Add("disposed");
                Cef.WaitForBrowsersToClose(10000);
                var count = BrowserRefCounter.Instance.Count;
                Require(count == 0, "Open browsers after disposal");
                Events.Add("browsersClosed");
                Report["samples"] = new[] { new { Events, OpenBrowsersAfterClose = count } };
                code = 0;
            }
            catch (Exception error) { Report["error"] = error.ToString(); }
            finally
            {
                if (initialized)
                {
                    try { Cef.Shutdown(); Report["shutdown"] = true; }
                    catch (Exception error) { Report["shutdownError"] = error.ToString(); code = 1; }
                }
                Report["exitCode"] = code;
                File.WriteAllText(Path.Combine(output, "browser.json"), JsonSerializer.Serialize(Report));
            }
            return code;
        }

        private sealed class PageHandler : RequestHandler
        {
            public volatile bool Observed;
            protected override bool OnBeforeBrowse(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request,
                bool userGesture, bool isRedirect)
            {
                if (frame.IsMain && request.Url == Page) { Observed = true; }
                return false;
            }
        }

        private static async Task CheckBrowserAsync(IWebBrowser browser, PageHandler handler)
        {
            Require(browser.IsBrowserInitialized && BrowserRefCounter.Instance.Count == 1, "Browser count");
            Require(handler.Observed, "Missing main frame request");
            Events.Add("navigation");
            var plugin = Assembly.LoadFrom(Path.Combine(Root, "plugins", "FrozenPlugin.dll"));
            var check = plugin.GetType("FrozenPlugin.BrowserCheck", true).GetMethod("Check");
            Require((bool)check.Invoke(null, new object[] { browser }), "Plugin");
            Report["plugin"] = plugin.FullName;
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
            var js = await browser.EvaluateScriptAsync("JSON.stringify(window.fixtureResult)");
            Require(js.Success && (string)js.Result == "{\"name\":\"CefSharp\",\"count\":42,\"ok\":true,\"entries\":[1,null,\"测试\"]}", "JavaScript");
            var failure = await browser.EvaluateScriptAsync("throw new Error('fixture-js-error')");
            Require(!failure.Success && failure.Message.Contains("fixture-js-error"), "JavaScript exception");
            Report["javascript"] = new { js.Result, exception = failure.Message };
            Events.Add("javascript");
            using (var client = browser.GetDevToolsClient())
            {
                var screenshot = await client.Page.CaptureScreenshotAsync(DevTools.Page.CaptureScreenshotFormat.Png);
                using (var stream = new MemoryStream(screenshot.Data))
                using (var png = new Bitmap(stream))
                {
                    Require(Valid(png), "PNG size or color");
                    Report["screenshot"] = new { PixelWidth = png.Width, PixelHeight = png.Height, rgb = "2d71b5" };
                }
                File.WriteAllBytes(Path.Combine(output, "screenshot.png"), screenshot.Data);
            }
            Events.Add("screenshot");
            Report["assemblies"] = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && a.GetName().Name.StartsWith("CefSharp", StringComparison.Ordinal))
                .Select(a => new { a.FullName, path = Relative(a.Location) }).OrderBy(a => a.FullName).ToArray();
            using (var process = Process.GetCurrentProcess())
            {
                Report["modules"] = process.Modules.Cast<ProcessModule>()
                    .Where(m => m.FileName.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
                    .Select(m => Relative(m.FileName)).OrderBy(path => path).ToArray();
            }
        }

        private static bool Valid(Bitmap image) => image != null && image.Size == View &&
            image.GetPixel(160, 120).ToArgb() == unchecked((int)0xff2d71b5);

        private static string Relative(string path)
        {
            Require(path.StartsWith(Root, StringComparison.OrdinalIgnoreCase), "Unexpected path " + path);
            return path.Substring(Root.Length).Replace('\\', '/');
        }

        private static void Require(bool ok, string message)
        {
            if (!ok) { throw new InvalidOperationException(message); }
        }
    }
}
