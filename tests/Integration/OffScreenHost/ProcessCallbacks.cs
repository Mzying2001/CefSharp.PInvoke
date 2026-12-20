using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Host = CefSharp.PInvoke.Hosting.OffScreenHost;

namespace OffScreenHost
{
    internal sealed class ProcessCallbacks : BrowserProcessHandler
    {
        private int contextThread;
        private int schedules;
        private long lastDelay;
        private readonly TaskCompletionSource<string> launch = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void OnContextInitialized()
        {
            if (Cef.CurrentlyOnThread(CefThreadIds.TID_UI)) { contextThread = Environment.CurrentManagedThreadId; }
        }

        protected override void OnScheduleMessagePumpWork(long delayMs)
        {
            Interlocked.Exchange(ref lastDelay, delayMs);
            Interlocked.Increment(ref schedules);
        }

        protected override bool OnAlreadyRunningAppRelaunch(IReadOnlyDictionary<string, string> commandLine, string currentDirectory)
        {
            bool valid = Environment.CurrentManagedThreadId == contextThread && Cef.CurrentlyOnThread(CefThreadIds.TID_UI)
                && commandLine is IDictionary<string, string> map && map.IsReadOnly
                && commandLine.TryGetValue("fixture-value", out var value) && value == "测试 value";
            launch.TrySetResult(valid ? currentDirectory : "");
            return true;
        }

        internal static int Run(CefSettings settings, string output, bool managed, bool pump)
        {
            var handler = new ProcessCallbacks();
            IApp app = new DefaultApp(handler, settings.CefCustomSchemes);
            int owner = Environment.CurrentManagedThreadId;
            if (!ReferenceEquals(app.BrowserProcessHandler, handler)) { throw new InvalidOperationException("Handler identity"); }
            if (pump)
            {
                settings.MultiThreadedMessageLoop = false;
                settings.ExternalMessagePump = true;
                if (OperatingSystem.IsLinux()) { settings.CefCommandLineArgs["ozone-platform"] = "headless"; }
                if (!Cef.Initialize(settings, true, app)) { throw new InvalidOperationException("Pump initialization"); }
                var timer = Stopwatch.StartNew();
                while ((handler.contextThread == 0 || handler.schedules == 0) && timer.Elapsed < TimeSpan.FromSeconds(10))
                {
                    Cef.DoMessageLoopWork();
                    Thread.Sleep(1);
                }
                Cef.Shutdown();
                if (owner != handler.contextThread || !handler.IsDisposed || !Cef.IsShutdown || handler.schedules <= 0)
                    throw new InvalidOperationException("External pump callbacks");
                File.WriteAllText(Path.Combine(output, "pump.json"), JsonSerializer.Serialize(new { handler.schedules, handler.lastDelay }));
                return 0;
            }
            int uiThread = 0, notified = -1;
            int code = Host.Run(settings, app, async () =>
            {
                uiThread = await Cef.UIThreadTaskFactory.StartNew(() => Environment.CurrentManagedThreadId);
                if (handler.contextThread != uiThread || OperatingSystem.IsMacOS() && owner != handler.contextThread) { throw new InvalidOperationException("Context thread"); }
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    ArgumentList = { output, "--relaunch", "--fixture-value=测试 value" },
                    WorkingDirectory = output,
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                if (managed) { start.ArgumentList.Add("--managed"); }
                using var child = Process.Start(start)!;
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
                finally { if (!child.HasExited) { child.Kill(true); } }
                var directory = await handler.launch.Task.WaitAsync(TimeSpan.FromSeconds(10));
                notified = child.ExitCode;
                if (notified != 24 || !Path.GetFullPath(output).Equals(directory,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException($"Relaunch {child.ExitCode} in '{directory}', expected '{output}'");
            });
            if (code != 0 || !handler.IsDisposed || !Cef.IsShutdown || OperatingSystem.IsMacOS() && handler.schedules <= 0)
                throw new InvalidOperationException($"Process callback shutdown {code}, schedules {handler.schedules}");
            File.WriteAllText(Path.Combine(output, "callbacks.json"), JsonSerializer.Serialize(new
            {
                uiThread, handler.contextThread, handler.schedules, handler.lastDelay, notified, shutdown = Cef.IsShutdown
            }));
            return code;
        }
    }
}
