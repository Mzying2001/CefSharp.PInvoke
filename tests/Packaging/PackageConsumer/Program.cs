using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using System.Text.Json;
#if Wpf
using CefSharp.Wpf;
#elif WinForms
using CefSharp.WinForms;
#elif OffScreen
using CefSharp.OffScreen;
#endif

namespace CefSharp.PInvoke.PackageConsumer
{
    internal static class Program
    {
        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            Trace.Listeners.Add(new TextWriterTraceListener(TraceLog));
            Trace.AutoFlush = true;
            try
            {
                if (File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Content.txt")).Trim() != "content")
                {
                    throw new InvalidDataException("Application content missing.");
                }
                var plugin = System.Reflection.Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "plugins", "FrozenPlugin.dll"));
                if (plugin.GetType("FrozenPlugin.BrowserCheck", true) == null) { throw new InvalidDataException("Plugin"); }
                var resources = new System.Resources.ResourceManager("PackageConsumer.Labels", typeof(Program).Assembly);
                if (resources.GetString("Title", new System.Globalization.CultureInfo("zh-CN")) != "浏览器")
                {
                    throw new InvalidDataException("Satellite resource missing.");
                }
                Run();
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            finally { Console.Error.WriteLine(TraceLog.ToString()); }
        }

        private static readonly StringWriter TraceLog = new StringWriter();
        private static string javascript;
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

        [DllImport("advapi32.dll")]
        private static extern bool IsTokenRestricted(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

        private static bool restrictedRenderer;
        private static int rendererPid;
        private static string rendererPath;

        private static void Run()
        {
            string library = null;
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using (var settings = new CefSettings())
            {
                var output = Environment.GetEnvironmentVariable("CONSUMER_WORK") ?? Environment.CurrentDirectory;
                // Standalone Windows fixture. https://issues.chromium.org/issues/541310282
                settings.CefCommandLineArgs.TryGetValue("disable-features", out var disabled);
                settings.CefCommandLineArgs["disable-features"] = string.Join(",",
                    (disabled ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Union(new[] { "AutofillAiWalletPrivatePasses", "AutofillAmbientAutofill" }));
                settings.RootCachePath = Path.Combine(output, "profile");
                settings.LogFile = Path.Combine(output, "cef.log");
#if CONSOLE_HOST
                SharedOffScreen.BrowserScenario.ConfigureGlobals(settings);
                var code = Hosting.OffScreenHost.Run(settings, async () =>
                {
                    RunBrowser();
                    await SharedOffScreen.BrowserScenario.RunAsync(Environment.GetEnvironmentVariable("CONSUMER_URL"), output);
                    library = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                        .Single(module => string.Equals(module.ModuleName, "libcef.dll", StringComparison.OrdinalIgnoreCase)).FileName;
                });
                if (code != 0 || !Cef.IsShutdown) { throw new InvalidOperationException($"OffScreen host returned {code}."); }
            }
#else
                if (!Cef.Initialize(settings)) { throw new InvalidOperationException("CEF initialization failed."); }
            }
            try
            {
                RunBrowser();
                Cef.WaitForBrowsersToClose(10000);
                library = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                    .Single(module => string.Equals(module.ModuleName, "libcef.dll", StringComparison.OrdinalIgnoreCase)).FileName;
            }
            finally
            {
                Cef.Shutdown();
            }
#endif
            var report = new
            {
                library,
                baseDirectory = AppContext.BaseDirectory,
                arguments = Environment.GetCommandLineArgs().Skip(1).ToArray(),
                rendererPid,
                restrictedRenderer,
                rendererPath,
                javascript,
                is64BitProcess = Environment.Is64BitProcess,
                getter = Cef.CefSharpVersion,
                control = typeof(ChromiumWebBrowser).FullName,
                assemblies = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => a.GetName().Name.StartsWith("CefSharp", StringComparison.Ordinal))
                    .Select(a => new { identity = a.FullName, path = a.Location, sha256 = Hash(a.Location) }).ToArray()
            };
            Console.WriteLine(JsonSerializer.Serialize(report));
        }

        private static void RunBrowser()
        {
            const string page = "data:text/html,<title>Package</title>";
#if OffScreen
            using var browser = new ChromiumWebBrowser(page, automaticallyCreateBrowser: false);
            var loaded = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser();
            if (!loaded.GetAwaiter().GetResult().Success) { throw new InvalidOperationException("Navigation failed."); }
            CheckAsync(browser).GetAwaiter().GetResult();
#else
            Exception failure = null;
            using var browser = new ChromiumWebBrowser(page);
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            browser.FrameLoadEnd += (s, e) =>
            {
                if (e.Frame.IsMain && e.Url.StartsWith("data:")) { loaded.TrySetResult(true); }
            };
#if Wpf
            var window = new System.Windows.Window { Width = 320, Height = 240, Content = browser, ShowInTaskbar = false };
            window.Loaded += async (sender, args) =>
#else
            using var window = new System.Windows.Forms.Form { ShowInTaskbar = false };
            window.Controls.Add(browser);
            window.Shown += async (sender, args) =>
#endif
            {
                try
                {
                    await loaded.Task;
                    await CheckAsync(browser);
                }
                catch (Exception error) { failure = error; }
                finally { window.Close(); }
            };
#if Wpf
            window.ShowDialog();
#else
            System.Windows.Forms.Application.Run(window);
#endif
            if (failure != null) { throw new InvalidOperationException("Browser failed.", failure); }
#endif
        }

        private static async Task CheckAsync(IWebBrowser browser)
        {
            // FrameLoadEnd and the renderer context notification travel independently.
            var timer = Stopwatch.StartNew();
            while (!browser.CanExecuteJavascriptInMainFrame)
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("The main frame did not announce its V8 context after navigation.");
                }
                await Task.Delay(10);
            }
            var js = await browser.EvaluateScriptAsync("document.title === 'Package' ? '页面 ' + (6 * 7) : 'failed'");
            if (!js.Success || (string)js.Result != "页面 42") { throw new InvalidOperationException("JS failed: " + js.Message); }
            javascript = (string)js.Result;
            var matches = Regex.Matches(TraceLog.ToString(), @"CEF renderer (\d+) for browser");
            if (matches.Count == 0) { throw new InvalidOperationException("Missing renderer handshake."); }
            rendererPid = int.Parse(matches[matches.Count - 1].Groups[1].Value);
            using var process = Process.GetProcessById(rendererPid);
            rendererPath = process.MainModule.FileName;
            if (!OpenProcessToken(process.Handle, 8, out var token)) { throw new System.ComponentModel.Win32Exception(); }
            using (token) { restrictedRenderer = IsTokenRestricted(token); }
        }

        private static string Hash(string path)
        {
            using (var hash = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
            }
        }
    }
}
