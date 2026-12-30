using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

int separator = Array.IndexOf(args, "--");
if (separator >= 0) { args = args[(separator + 1)..]; }
if (args.Length != 2) { throw new ArgumentException("Expected a URL and an output directory."); }
string url = args[0];
string directory = Path.GetFullPath(args[1]);
Directory.CreateDirectory(directory);
Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
Trace.AutoFlush = true;
if (url == "deployment-probe") { return LoadedModules.Probe(directory); }
using var settings = LoadedModules.Settings(directory);
SharedOffScreen.BrowserScenario.ConfigureGlobals(settings);
return CefSharp.PInvoke.Hosting.OffScreenHost.Run(settings, async () =>
{
    if (Environment.GetEnvironmentVariable("CEF_PINVOKE_TEST_DISPLAY_PERMISSIONS") == "1")
    {
        await SharedOffScreen.BrowserScenario.VerifyDisplayPermissionsAsync(url, directory);
        return;
    }
    await SharedOffScreen.BrowserScenario.RunAsync(url, directory);
    await OffScreenHost.ControlChecks.BehaviorAsync(url, directory, async () =>
    {
        LoadedModules.Record(directory);
        var readyPath = Path.Combine(directory, "ready.json");
        await File.WriteAllTextAsync(readyPath + ".tmp", JsonSerializer.Serialize(new
        {
            processId = Environment.ProcessId,
            executablePath = Environment.ProcessPath,
            initialUrl = url
        }));
        File.Move(readyPath + ".tmp", readyPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!File.Exists(Path.Combine(directory, "processes-inspected")))
        {
            await Task.Delay(50, timeout.Token);
        }
    });
});
