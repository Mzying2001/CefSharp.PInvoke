#if LIVE_PROTOCOL
using CefSharp;
using CefSharp.BrowserSubprocess;
using CefSharp.OffScreen;
using System.Text.Json;

internal static class SelfHostProbe
{
    internal const string Trace = "CEF_TEST_SELF_HOST_TRACE";

    internal const string DetachSignal = "CEF_TEST_RENDERER_EXIT_EVENT";

    internal static int Child(string[] args, string trace)
    {
        string role = args.Single(a => a.StartsWith("--type=", StringComparison.Ordinal))[7..];
        string entry = Path.Combine(trace, Environment.ProcessId.ToString());
        File.WriteAllText(entry + ".role", role);
        if (role == "renderer" && Environment.GetEnvironmentVariable(DetachSignal) is string name)
        {
            // Only the live event fixture signals its own renderers after all other observations.
            var signal = EventWaitHandle.OpenExisting(name);
            new Thread(() =>
            {
                signal.WaitOne();
                Environment.Exit(0);
            }) { IsBackground = true }.Start();
        }
        int result = SelfHost.Main(args);
        File.WriteAllText(entry + ".exit", result.ToString());
        return result;
    }

    internal static void Run(string output)
    {
        try
        {
            string trace = Directory.CreateDirectory(output + "." + Guid.NewGuid().ToString("N")).FullName;
            Environment.SetEnvironmentVariable(Trace, trace);
            int main = SelfHost.Main(Environment.GetCommandLineArgs()[1..]);
            if (main != -1) throw new InvalidOperationException("Unexpected browser entry code");
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using var settings = new CefSettings
            {
                RootCachePath = Path.Combine(trace, "profile"),
                BrowserSubprocessPath = Environment.ProcessPath!
            };
            WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
            if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
            string title;
            var renderers = new List<System.Diagnostics.Process>();
            try
            {
                using var view = new ChromiumWebBrowser("data:text/html,<title>self-host</title>");
                var timeout = TimeSpan.FromSeconds(15);
                view.WaitForInitialLoadAsync().WaitAsync(timeout).GetAwaiter().GetResult();
                var response = view.EvaluateScriptAsync("document.title").WaitAsync(timeout).GetAwaiter().GetResult();
                if (!response.Success || response.Result is not "self-host") throw new InvalidDataException(response.Message);
                title = (string)response.Result;
                foreach (string file in Directory.GetFiles(trace, "*.role"))
                {
                    if (File.ReadAllText(file) != "renderer") continue;
                    try
                    {
                        var process = System.Diagnostics.Process.GetProcessById(int.Parse(Path.GetFileNameWithoutExtension(file)));
                        if (!process.HasExited && process.MainModule?.FileName == Environment.ProcessPath)
                        {
                            _ = process.Handle;
                            renderers.Add(process);
                        }
                        else process.Dispose();
                    }
                    catch (ArgumentException) { } // A speculative renderer may already have exited.
                }
                if (renderers.Count == 0) throw new InvalidDataException("Missing live renderer");
            }
            finally
            {
                try { Cef.WaitForBrowsersToClose(10000); }
                finally { Cef.Shutdown(); }
            }
            foreach (var process in renderers)
            {
                using (process)
                {
                    if (!process.WaitForExit(5000)) throw new TimeoutException("Renderer still running");
                    if (process.ExitCode != 0) throw new InvalidDataException($"Renderer exit {process.ExitCode}");
                }
            }
            if (!Directory.GetFiles(trace, "*.exit").Any(file =>
                File.ReadAllText(Path.ChangeExtension(file, ".role")) == "utility" && File.ReadAllText(file) == "0"))
                throw new InvalidDataException("No completed utility");
            File.WriteAllText(output, JsonSerializer.Serialize(new[]
            {
                new { main, title, rendererExit = 0, utilityExit = 0, shutdown = true }
            }));
            // The parent runner can remove the profile after CEF releases its metrics mapping at exit.
        }
        catch (Exception error)
        {
            File.WriteAllText(output + ".error", error.ToString());
            Environment.ExitCode = 1;
        }
    }
}
#endif
