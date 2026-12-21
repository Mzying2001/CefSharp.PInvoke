using CefSharp;
using CefSharp.Enums;
using CefSharp.Handler;
using CefSharp.Internals;
using CefSharp.Wpf;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private static int RunSecondInstance(string[] args)
        {
            // The Release bootstrap starts managed code in the executable directory.
            string output = args[3];
            try
            {
                CefSharpSettings.ShutdownOnExit = false;
                using var settings = new CefSettings
                {
                    RootCachePath = Path.Combine(output, "profile"),
                    LogFile = Path.Combine(output, "relaunch.log")
                };
                if (args[1] == "official")
                {
                    settings.BrowserSubprocessPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CefSharp.BrowserSubprocess.exe");
                }
                WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
                bool initialized = args[2] == "sync" ? Cef.Initialize(settings) :
                    Cef.InitializeAsync(settings).GetAwaiter().GetResult();
                if (initialized) { Cef.Shutdown(); }
                Require(!initialized && Cef.IsInitialized == false, "Second instance must exit early");
                Require(GlobalContextInitialized.Task.Status == TaskStatus.RanToCompletion && !GlobalContextInitialized.Task.Result,
                    "Global context must complete with false");
                // Return the observed native code to the parent for comparison with the official Runtime.
                return (int)Cef.GetExitCode();
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(output, "relaunch-error.txt"), error.ToString());
                return 1;
            }
        }

        private sealed class RelaunchHandler : BrowserProcessHandler
        {
            private readonly TaskCompletionSource<uint> initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<string> syncLaunch = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<string> asyncLaunch = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override void OnContextInitialized() => initialized.SetResult(GetCurrentThreadId());

            protected override bool OnAlreadyRunningAppRelaunch(IReadOnlyDictionary<string, string> commandLine, string currentDirectory)
            {
                var result = commandLine.ContainsKey("sync") ? syncLaunch : asyncLaunch;
                bool valid = initialized.Task.IsCompleted && initialized.Task.Result == GetCurrentThreadId() &&
                    (commandLine.ContainsKey("sync") || commandLine.ContainsKey("async")) &&
                    commandLine.TryGetValue("relaunch", out var arg) && arg == "" &&
                    commandLine.TryGetValue("fixture-value", out var value) && value == "测试 value" &&
                    commandLine is IDictionary<string, string> dictionary && dictionary.IsReadOnly;
                result.TrySetResult(valid ? currentDirectory : "");
                return true;
            }

            internal async Task<Dictionary<string, int>> VerifyAsync(string output, bool official, uint uiThread)
            {
                await Within(initialized.Task, "OnContextInitialized");
                Require(await initialized.Task == uiThread, "Context callback on CEF UI thread");
                var exitCodes = new Dictionary<string, int>();
                using var owner = Process.GetCurrentProcess();
                string executable = owner.MainModule!.FileName;
                string workingDirectory = Path.GetDirectoryName(executable)!;
                foreach (string mode in new[] { "sync", "async" })
                {
                    using var child = Process.Start(new ProcessStartInfo(executable,
                        $"relaunch {(official ? "official" : "replacement")} {mode} \"{output}\" \"--fixture-value=测试 value\"")
                    {
                        UseShellExecute = false,
                        WorkingDirectory = workingDirectory
                    }) ?? throw new InvalidOperationException("Failed to launch the second instance.");
                    if (!await Task.Run(() => child.WaitForExit(10000)))
                    {
                        child.Kill();
                        throw new TimeoutException("Second instance failed to exit");
                    }
                    Require(child.ExitCode == (int)ResultCode.NormalExitProcessNotified,
                        $"Unexpected second instance exit code {child.ExitCode} ({mode})");
                    exitCodes[mode] = child.ExitCode;
                    var callback = mode == "sync" ? syncLaunch.Task : asyncLaunch.Task;
                    await Within(callback, "OnAlreadyRunningAppRelaunch");
                    Require(string.Equals(await callback, workingDirectory, StringComparison.OrdinalIgnoreCase), "Relaunch arguments, directory and thread");
                }
                return exitCodes;
            }
        }
    }
}
