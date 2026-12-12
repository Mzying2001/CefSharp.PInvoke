using CefSharp.OffScreen;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.Switch
{
    internal static partial class Program
    {
        private static CefSettingsBase CreateSettings() => new CefSettings();
        private static void RunHost() => RunAsync().GetAwaiter().GetResult();

        private static async Task RunAsync()
        {
            var handler = new PageHandler();
            using var browser = new ChromiumWebBrowser(Page, automaticallyCreateBrowser: false) { Size = View, RequestHandler = handler };
            var loaded = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser();
            Require((await loaded).Success, "Initial navigation");
            var clock = Stopwatch.StartNew();
            while (true)
            {
                using (var bitmap = browser.ScreenshotOrNull())
                {
                    if (Valid(bitmap)) { break; }
                }
                if (clock.Elapsed.TotalSeconds > 15) { throw new TimeoutException("OSR Bitmap"); }
                await Task.Delay(50);
            }
            Events.Add("bitmap");
            await CheckBrowserAsync(browser, handler);
        }
    }
}
