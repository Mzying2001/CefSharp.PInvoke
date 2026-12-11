using CefSharp.DevTools.Page;
using CefSharp.OffScreen;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

internal static class PortableBrowserFixture
{
    internal static int Run(string url, string directory, bool inspectProcesses = false) => OffScreenHost.Run(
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
            var script = await browser.EvaluateScriptAsync("return window.fixtureResult.count;",
                timeout: TimeSpan.FromSeconds(10), useImmediatelyInvokedFuncExpression: true);
            if (!script.Success || script.Result is not 42)
            {
                throw new InvalidOperationException($"Portable OffScreen JavaScript evaluation failed. {script.Message}");
            }
            var promise = await browser.EvaluateScriptAsPromiseAsync("return await Promise.resolve(window.fixtureResult.count);",
                TimeSpan.FromSeconds(10));
            if (!promise.Success || promise.Result is not 42)
            {
                throw new InvalidOperationException($"Portable OffScreen Promise evaluation failed. {promise.Message}");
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

            if (inspectProcesses)
            {
                var readyPath = Path.Combine(directory, "portable-ready.json");
                await File.WriteAllTextAsync(readyPath + ".tmp", JsonSerializer.Serialize(new
                {
                    processId = Environment.ProcessId,
                    initialUrl = url,
                    finalUrl = browser.Address
                }));
                File.Move(readyPath + ".tmp", readyPath);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!File.Exists(Path.Combine(directory, "processes-inspected")))
                {
                    await Task.Delay(50, timeout.Token);
                }
            }
        }, headless: true, width: 320, height: 240);
}
