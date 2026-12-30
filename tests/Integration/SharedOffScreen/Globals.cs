using CefSharp;
using CefSharp.OffScreen;
using System;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        internal static async Task VerifyTasksAsync()
        {
            var timeout = TimeSpan.FromSeconds(10);
            foreach (var (factory, thread) in new[]
            {
                (Cef.UIThreadTaskFactory, CefThreadIds.TID_UI),
                (Cef.IOThreadTaskFactory, CefThreadIds.TID_IO),
                (Cef.FileThreadTaskFactory, CefThreadIds.TID_FILE_BACKGROUND)
            })
            {
                var scheduler = (CefSharp.Internals.ITaskScheduler)factory.Scheduler;
                await factory.StartNew(() =>
                {
                    if (!Cef.CurrentlyOnThread(thread)) { throw new InvalidOperationException($"Expected {thread}"); }
                    var nested = new Task(() =>
                    {
                        if (!Cef.CurrentlyOnThread(thread)) { throw new InvalidOperationException("Inline thread"); }
                    });
                    nested.RunSynchronously(factory.Scheduler);
                    scheduler.ExecuteTask(nested);
                }).WaitAsync(timeout);
                try
                {
                    await factory.StartNew(() => throw new ApplicationException("scheduled")).WaitAsync(timeout);
                    throw new InvalidOperationException("Lost task exception.");
                }
                catch (ApplicationException e) when (e.Message == "scheduled") { }

                var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                if (!Cef.PostDelayedAction(thread, () => delayed.TrySetResult(
                    Cef.CurrentlyOnThread(thread) && timer.ElapsedMilliseconds >= 30), 50) ||
                    !await delayed.Task.WaitAsync(timeout))
                {
                    throw new InvalidOperationException($"Delayed dispatch on {thread} failed.");
                }
            }
        }

        private sealed class PageFactory : ISchemeHandlerFactory
        {
            public IResourceHandler Create(IBrowser browser, IFrame frame, string schemeName, IRequest request) =>
                new ByteArrayResourceHandler("text/html", System.Text.Encoding.UTF8.GetBytes("<body>scheme-page</body>"));
        }

        public static void ConfigureGlobals(CefSettingsBase settings)
        {
            if (OperatingSystem.IsLinux())
            {
                // The headless runner has no GPU. Use the bundled ANGLE software device for the WebGL control.
                settings.CefCommandLineArgs["use-gl"] = "angle";
                settings.CefCommandLineArgs["use-angle"] = "swiftshader";
            }
            if (AudioDisconnect.Enabled && !OperatingSystem.IsWindows())
                settings.CefCommandLineArgs["enable-features"] = "AudioServiceOutOfProcess";
            // OffScreen defaults to --mute-audio, which suppresses the audio handler.
            settings.CefCommandLineArgs.Remove("mute-audio");
            settings.CefCommandLineArgs["use-fake-device-for-media-stream"] = "";
            settings.UncaughtExceptionStackSize = 8;
            CefSharpSettings.FocusedNodeChangedEnabled = true;
            settings.UserAgentProduct = "Fixture/1";
            settings.UserAgent = "CefFixture/1";
            settings.AcceptLanguageList = "en-US,en";
            settings.JavascriptFlags = "--expose-gc";
            settings.CookieableSchemesList = "fixture";
            settings.CookieableSchemesExcludeDefaults = false;
            settings.ChromePolicyId = string.Empty;
            settings.RegisterScheme(new CefCustomScheme
            {
                SchemeName = "Fixture", DomainName = "example", IsStandard = true, IsSecure = true,
                SchemeHandlerFactory = new PageFactory()
            });
            if (System.Linq.Enumerable.Single(settings.CefCustomSchemes).SchemeName != "fixture" ||
                settings.UserAgentProduct != "Fixture/1" || settings.UserAgent != "CefFixture/1" ||
                settings.AcceptLanguageList != "en-US,en" || settings.JavascriptFlags != "--expose-gc" ||
                settings.CookieableSchemesList != "fixture" || settings.CookieableSchemesExcludeDefaults ||
                settings.ChromePolicyId != string.Empty)
            {
                throw new InvalidOperationException("Process settings did not round trip.");
            }
        }

        internal static async Task VerifySchemeAsync()
        {
            using var page = new ChromiumWebBrowser("fixture://example/test");
            var load = await page.WaitForInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (!load.Success) { throw new InvalidOperationException($"Custom scheme load failed: {load.ErrorCode}"); }
            await WaitForScriptContextAsync(page);
            var result = await page.EvaluateScriptAsync(
                "document.cookie='probe=yes'; [location.origin, document.body.innerText, navigator.userAgent, typeof gc, document.cookie].join('|')",
                TimeSpan.FromSeconds(5));
            if (!result.Success || !Equals(result.Result, "fixture://example|scheme-page|CefFixture/1|function|probe=yes"))
            {
                throw new InvalidOperationException($"Custom scheme navigation: {load.ErrorCode} {result.Result} {result.Message}");
            }
        }

        internal static async Task VerifyGlobalsAsync(ChromiumWebBrowser browser, string url)
        {
            var parts = Cef.ParseUrl("https://user:pass@EXAMPLE.org:8443/path?q=1#end");
            if (parts is not { Username: "user", Password: "pass", Host: "example.org", Port: 8443,
                Scheme: "https", Path: "/path", Query: "q=1", Fragment: "end", Origin: "https://example.org:8443/" } ||
                Cef.ParseUrl("invalid") != null || Cef.ParseUrl(null) != null ||
                Cef.GetMimeType(".html") != "text/html" || Cef.GetMimeType("unknownext") != "application/octet-stream" ||
                Cef.ColorSetARGB(255, 10, 11, 12) != 0xff0a0b0c ||
                !Cef.CefVersion.EndsWith(Cef.ChromiumVersion, StringComparison.Ordinal) ||
                Cef.ApiHash(Cef.ApiVersion) != Cef.ApiHashPlatform || Cef.ApiHash(Cef.ApiVersion, 2) != Cef.CefCommitHash ||
                Cef.MapChromeCommandNameToId("IDC_BACK") <= 0 || Cef.MapChromeCommandNameToId("") != -1)
            {
                throw new InvalidOperationException("CEF utility result mismatch.");
            }
            try { Cef.GetMimeType(null); throw new InvalidOperationException("Missing MIME argument validation."); }
            catch (ArgumentNullException) { }
            _ = Cef.IsWindows10OrGreater();
            _ = Cef.GetMinLogLevel();
            _ = Cef.CrashReportingEnabled;
            Cef.SetCrashKeyValue("fixture", "globals");

            string source = new Uri(url).GetLeftPart(UriPartial.Authority);
            // The official network service still enforces CORS for fetch without ACAO.
            async Task CheckAccess()
            {
                var response = await browser.EvaluateScriptAsPromiseAsync(
                    "return fetch('http://localhost:' + location.port + location.pathname).then(r => r.ok, () => false);",
                    TimeSpan.FromSeconds(5));
                if (!response.Success || response.Result is not false)
                {
                    throw new InvalidOperationException($"Unexpected cross-origin fetch: {response.Result} {response.Message}");
                }
            }
            await CheckAccess();
            try
            {
                if (!Cef.AddCrossOriginWhitelistEntry(source, "http", "localhost", false)) { throw new InvalidOperationException("Add"); }
                await CheckAccess();
                if (!Cef.RemoveCrossOriginWhitelistEntry(source, "http", "localhost", false)) { throw new InvalidOperationException("Remove"); }
                await CheckAccess();
                if (!Cef.AddCrossOriginWhitelistEntry(source, "http", "localhost", false)) { throw new InvalidOperationException("Re-add"); }
                await CheckAccess();
            }
            finally
            {
                if (!Cef.ClearCrossOriginWhitelist()) { throw new InvalidOperationException("Clear"); }
            }
            await CheckAccess();
        }
    }
}
