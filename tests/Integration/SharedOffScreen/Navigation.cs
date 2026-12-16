using CefSharp;
using CefSharp.OffScreen;
using System;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        public static async Task RunAsync(string url, string output)
        {
            using var browser = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false)
            {
                Size = new Size(320, 240)
            };
            var initial = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser();
            var response = await initial.WaitAsync(TimeSpan.FromSeconds(15));
            if (!response.Success) { throw new InvalidOperationException($"Navigation failed: {response.ErrorCode}"); }
            await WaitForScriptContextAsync(browser);
            var observations = await RunAsync(browser, async () =>
            {
                var result = await browser.LoadUrlAsync(url + "?reload=1").WaitAsync(TimeSpan.FromSeconds(15));
                if (!result.Success) { throw new InvalidOperationException($"Reload failed: {result.ErrorCode}"); }
                await WaitForScriptContextAsync(browser);
            }, output);
            File.WriteAllText(Path.Combine(output, "observations.json"), JsonSerializer.Serialize(observations));
            var hashes = new
            {
                business = Digest(typeof(BrowserScenario)),
                control = Digest(typeof(ChromiumWebBrowser)),
                runtime = Digest(typeof(CefSharp.Core.Cef))
            };
            File.WriteAllText(Path.Combine(output, "images.json"), JsonSerializer.Serialize(hashes));
        }

        public static async Task WaitForScriptContextAsync(ChromiumWebBrowser browser)
        {
            // CEF load completion and the renderer context notification travel independently.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!browser.CanExecuteJavascriptInMainFrame)
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException($"Main V8 context missing after loading {browser.Address}.");
                }
                await Task.Delay(10);
            }
        }

        private static string Digest(Type type)
        {
            string path = type.Assembly.Location;
            return path.Length == 0 ? type.Module.ModuleVersionId.ToString() :
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        }
    }
}
