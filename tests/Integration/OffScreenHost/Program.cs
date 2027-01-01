using CefSharp;
using CefSharp.OffScreen;
using OffScreenHost;
using System;
using System.Drawing;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Linq;
using System.Threading.Tasks;

if (args.Any(arg => arg.StartsWith("--type=", StringComparison.Ordinal)))
    return new CefSharp.BrowserSubprocess.BrowserSubprocessExecutable().Main(args, new SharedOffScreen.RenderProcessProbe(true));

BrowserSettingsChecks.Run();
if (args is ["--check-browser-settings"]) { return 0; }
RenderChecks.Run();
if (args is ["--render"]) { return 0; }
var output = Path.GetFullPath(args[0]);
Directory.CreateDirectory(output);
if (args.Contains("--implicit"))
{
    // Preserve implicit initialization, which has no CefSettings hook.
    if (OperatingSystem.IsWindows())
    {
        var configured = WindowsTestBrowserSettings.ImplicitArguments(args);
        if (!args.SequenceEqual(configured))
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            }
            foreach (var argument in configured) { start.ArgumentList.Add(argument); }
            using var child = Process.Start(start)!;
            if (!child.WaitForExit(30000))
            {
                child.Kill(entireProcessTree: true);
                throw new TimeoutException("Implicit browser initialization timed out.");
            }
            return child.ExitCode;
        }
    }
    using (var implicitBrowser = new ChromiumWebBrowser(args[1]))
    {
        var load = implicitBrowser.WaitForInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        if (!load.Success || Cef.IsInitialized != true) { throw new InvalidOperationException("Implicit initialization failed."); }
    }
    Cef.Shutdown();
    return Cef.IsShutdown ? 0 : 1;
}
using var settings = new CefSettings
{
    RootCachePath = Path.Combine(output, "profile"),
    LogFile = Path.Combine(output, "cef.log")
};
if (OperatingSystem.IsLinux() && args.Contains("--managed"))
{
    settings.BrowserSubprocessPath = Path.Combine(AppContext.BaseDirectory, "subprocess", "Backend.Subprocess");
    settings.CefCommandLineArgs.Add("no-sandbox");
    settings.CefCommandLineArgs.Add("no-zygote");
}

WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
SharedOffScreen.BrowserScenario.ConfigureGlobals(settings);
if (args.Contains("--display-permissions"))
{
    return ConsoleApplication.Run(settings, () => SharedOffScreen.BrowserScenario.VerifyDisplayPermissionsAsync(args[1], output));
}
if (args.Contains("--renderer-probe"))
{
    if (!OperatingSystem.IsMacOS()) settings.BrowserSubprocessPath = Environment.ProcessPath;
    return ConsoleApplication.Run(settings, async () =>
    {
        using var browser = new ChromiumWebBrowser("about:blank");
        await browser.WaitForInitialLoadAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var evidence = await SharedOffScreen.RenderProcessProbe.VerifyAsync(browser, args[1]);
        File.WriteAllText(Path.Combine(output, "renderer.json"), JsonSerializer.Serialize(evidence));
    });
}
if (args.Contains("--callbacks")) { return ProcessCallbacks.Verify(settings, output, args.Contains("--managed"), args.Contains("--pump")); }
if (args.Contains("--relaunch"))
{
    return ConsoleApplication.Run(settings, () => throw new InvalidOperationException("Relaunch entered application code."));
}
using var trace = new TextWriterTraceListener(Path.Combine(output, "runtime.log"));
Trace.Listeners.Add(trace);
Trace.AutoFlush = true;
Task.Run(RejectRun).GetAwaiter().GetResult();
bool fail = args.Contains("--throw");
bool called = false;
try
{
    int code = ConsoleApplication.Run(settings, async () =>
    {
        if (called || Cef.IsInitialized != true || Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
        {
            throw new InvalidOperationException("Invalid application dispatch.");
        }
        called = true;
        await Cef.UIThreadTaskFactory.StartNew(() =>
        {
            if (!Cef.CurrentlyOnThread(CefThreadIds.TID_UI))
            {
                throw new InvalidOperationException("Expected a CEF UI task.");
            }
        }).WaitAsync(TimeSpan.FromSeconds(10));
        if (args.Contains("--cookie-write") || args.Contains("--cookie-read"))
        {
            await CookieFixture.VerifyRestartAsync(Path.Combine(output, "profile", "cookies"), args.Contains("--cookie-write"));
            return;
        }
        if (fail) { throw new ApplicationException("fixture failure"); }
        if (OperatingSystem.IsWindows())
        {
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { output, "--relaunch" },
                CreateNoWindow = true,
                UseShellExecute = false
            })!;
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (child.ExitCode != 24) { throw new InvalidOperationException($"Relaunch returned {child.ExitCode}."); }
        }
        await SharedOffScreen.BrowserScenario.RunAsync(args[1], output);
        await ControlChecks.NavigationAsync(args[1]);
        await ControlChecks.BehaviorAsync(args[1], output);
        await ControlChecks.CloseAsync(args[1]);
        using var browser = new ChromiumWebBrowser("data:text/html,<title>Ready</title><script>window.answer=6*7</script><body style='background:red'>", automaticallyCreateBrowser: false);
        browser.Size = new Size(320, 240);
        var handler = (DefaultRenderHandler)browser.RenderHandler;
        var load = browser.WaitForInitialLoadAsync();
        browser.CreateBrowser();
        var result = await load.WaitAsync(TimeSpan.FromSeconds(30));
        if (!result.Success) { throw new InvalidOperationException(result.ErrorCode.ToString()); }
        await SharedOffScreen.BrowserScenario.WaitForScriptContextAsync(browser);
        var response = await browser.EvaluateScriptAsync("window.answer", TimeSpan.FromSeconds(5));
        if (!response.Success || response.Result is not 42) { throw new InvalidOperationException(response.Message); }
        await CheckView(1);
        byte[] png = await browser.CaptureScreenshotAsync().WaitAsync(TimeSpan.FromSeconds(15));
        File.WriteAllBytes(Path.Combine(output, "view.png"), png);
        var clip = new CefSharp.DevTools.Page.Viewport { X = 12, Y = 8, Width = 64, Height = 40, Scale = 1 };
        File.WriteAllBytes(Path.Combine(output, "red-clip.png"), await browser.CaptureScreenshotAsync(viewport: clip));
        await browser.ResizeAsync(320, 240, 2).WaitAsync(TimeSpan.FromSeconds(10));
        await CheckView(2);
        Console.WriteLine($"Script {response.Result}, PNG {png.Length} bytes.");

        async Task CheckView(int scale)
        {
            if (!handler.GetScreenPoint(7, 11, out int x, out int y) ||
                (x, y) != (OperatingSystem.IsMacOS() ? (7, 11) : (7 * scale, 11 * scale)) ||
                handler.GetViewRect().Width != 320 || handler.GetViewRect().Height != 240 ||
                handler.GetScreenInfo()?.DeviceScaleFactor != scale)
            {
                throw new InvalidOperationException($"Invalid {scale}x view coordinates.");
            }
            using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                lock (handler.BitmapLock)
                {
                    var view = handler.BitmapBuffer;
                    if (view.Width == 320 * scale && view.Height == 240 * scale &&
                        view.NumberOfBytes == 4 * view.Width * view.Height &&
                        view.Buffer.AsSpan(0, 4).SequenceEqual(new byte[] { 0, 0, 255, 255 })) { return; }
                }
                await Task.Delay(20, deadline.Token);
            }
        }
    });
    if (fail || !called || code != 0) { throw new InvalidOperationException($"Unexpected host exit {code}."); }
}
catch (ApplicationException error) when (fail && called && error.Message == "fixture failure")
{
    Console.WriteLine("Application exception propagated.");
}
if (!Cef.IsShutdown || Cef.IOThreadTaskFactory != null || Cef.FileThreadTaskFactory != null ||
    Cef.PostDelayedAction(CefThreadIds.TID_UI, () => { }, 0))
{
    throw new InvalidOperationException("Task dispatch survived shutdown.");
}
RejectRun();
var loaded = AppDomain.CurrentDomain.GetAssemblies()
    .Where(a => a.GetName().Name?.StartsWith("CefSharp", StringComparison.Ordinal) == true)
    .ToDictionary(a => a.GetName().Name!, a => new
    {
        a.FullName, a.Location, types = a.GetTypes().Length,
        sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(a.Location))).ToLowerInvariant()
    });
File.WriteAllText(Path.Combine(output, "loaded.json"), JsonSerializer.Serialize(loaded));
Console.WriteLine("OffScreen host shutdown passed.");
return 0;

void RejectRun()
{
    try { ConsoleApplication.Run(settings, () => Task.CompletedTask); }
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException("Host accepted an invalid invocation.");
}
