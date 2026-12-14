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
            var observations = await RunAsync(browser, async () =>
            {
                var result = await browser.LoadUrlAsync(url + "?reload=1").WaitAsync(TimeSpan.FromSeconds(15));
                if (!result.Success) { throw new InvalidOperationException($"Reload failed: {result.ErrorCode}"); }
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

        private static string Digest(Type type) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(type.Assembly.Location))).ToLowerInvariant();
    }
}
