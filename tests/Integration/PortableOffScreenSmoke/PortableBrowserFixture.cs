using CefSharp.DevTools.Page;
using CefSharp.OffScreen;
using System;
using System.IO;
using System.Threading.Tasks;

internal static class PortableBrowserFixture
{
    internal static int Run(string url, string directory) => OffScreenHost.Run(
        Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"), async () =>
        {
            await using var browser = new ChromiumWebBrowser(url);
            try
            {
                await browser.InitialLoad.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"Portable browser initialized: {browser.IsBrowserInitialized}. Navigation to '{url}' timed out.", error);
            }
            if (!browser.IsBrowserInitialized || browser.Address != url)
            {
                throw new InvalidOperationException("Portable OffScreen navigation did not complete.");
            }

            await File.WriteAllBytesAsync(Path.Combine(directory, "screenshot.png"), await browser.CaptureScreenshotAsync());
            var viewport = new Viewport { X = 12, Y = 8, Width = 64, Height = 40, Scale = 1 };
            await File.WriteAllBytesAsync(Path.Combine(directory, "clip.png"),
                await browser.CaptureScreenshotAsync(CaptureScreenshotFormat.Png, viewport: viewport));

            await browser.LoadAsync(url + "?reload=1");
            if (!browser.Address.EndsWith("?reload=1", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The portable browser did not navigate again.");
            }
        }, headless: true, width: 320, height: 240);
}
