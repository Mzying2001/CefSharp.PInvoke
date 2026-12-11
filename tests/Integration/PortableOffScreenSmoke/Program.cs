using CefSharp.DevTools.Page;
using CefSharp.OffScreen;
using System;
using System.Diagnostics;
using System.IO;

int separator = Array.IndexOf(args, "--");
if (separator >= 0)
{
    args = args[(separator + 1)..];
}
if (args.Length == 3 && args[0] == "portable")
{
    args = args[1..];
}
if (args.Length != 2)
{
    throw new ArgumentException("Usage: PortableOffScreenSmoke <URL> <output directory>");
}

string directory = args[1];
Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
Trace.AutoFlush = true;
Console.WriteLine("Starting portable OffScreen host.");
return OffScreenHost.Run(Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"), async () =>
{
    Console.WriteLine("CEF UI context ready.");
    await using var browser = new ChromiumWebBrowser(args[0]);
    try
    {
        await browser.InitialLoad.WaitAsync(TimeSpan.FromSeconds(15));
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Portable browser initialization: {browser.IsBrowserInitialized}. Initial navigation: {browser.InitialLoad.Status}. {error}");
        throw;
    }
    Console.WriteLine("Initial navigation complete.");
    if (!browser.IsBrowserInitialized || browser.Address != args[0])
    {
        throw new InvalidOperationException("Portable OffScreen navigation did not complete.");
    }
    await File.WriteAllBytesAsync(Path.Combine(directory, "screenshot.png"), await browser.CaptureScreenshotAsync());
    var viewport = new Viewport { X = 12, Y = 8, Width = 64, Height = 40, Scale = 1 };
    await File.WriteAllBytesAsync(Path.Combine(directory, "clip.png"),
        await browser.CaptureScreenshotAsync(CaptureScreenshotFormat.Png, viewport: viewport));
    Console.WriteLine("Screenshots captured.");

    await browser.LoadAsync(args[0] + "?reload=1");
    if (!browser.Address.EndsWith("?reload=1", StringComparison.Ordinal))
    {
        throw new InvalidOperationException("The portable browser did not navigate again.");
    }
}, headless: true, width: 320, height: 240);
