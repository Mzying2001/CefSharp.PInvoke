using CefSharp;
using CefSharp.Enums;
using CefSharp.Handler;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace CefSharp.PInvoke.WindowsControls
{
    internal static partial class Program
    {
        private sealed class LoopHandler : BrowserProcessHandler
        {
            internal int Schedules;
            internal int ContextThread;

            protected override void OnScheduleMessagePumpWork(long delayMs) => Interlocked.Increment(ref Schedules);
            protected override void OnContextInitialized() => ContextThread = Environment.CurrentManagedThreadId;
        }

        private sealed class LoopApp(LoopHandler handler) : DefaultApp(handler, Array.Empty<CefCustomScheme>())
        {
            internal int RegistrationThread;

            protected override void OnRegisterCustomSchemes(ISchemeRegistrar registrar)
            {
                if (registrar.AddCustomScheme("loopfixture", SchemeOptions.Standard))
                {
                    RegistrationThread = Environment.CurrentManagedThreadId;
                }
            }
        }

        private static int RunLoop(string[] args)
        {
            string output = args[3];
            try
            {
                CefSharpSettings.ShutdownOnExit = false;
                Require(Cef.ExecuteProcess() == -1, "Browser process exit code");
                bool external = args[1] == "external";
                using var settings = new CefSharp.OffScreen.CefSettings
                {
                    MultiThreadedMessageLoop = false,
                    ExternalMessagePump = external,
                    RootCachePath = Path.Combine(output, "profile"),
                    LogFile = Path.Combine(output, "cef.log")
                };
                if (args[2] == "official")
                {
                    settings.BrowserSubprocessPath = Path.Combine(AppContext.BaseDirectory, "CefSharp.BrowserSubprocess.exe");
                }
                WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
                settings.CefCommandLineArgs.Add("disable-background-networking");
                int owner = Environment.CurrentManagedThreadId;
                var handler = new LoopHandler();
                var app = new LoopApp(handler);
                Require(ReferenceEquals(((IApp)app).BrowserProcessHandler, handler), "IApp handler identity");
                Require(Cef.Initialize(settings, false, app), "IApp initialization");
                bool dispatched = false;
                Require(Cef.PostDelayedAction(CefThreadIds.TID_UI, () =>
                {
                    dispatched = Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
                    if (!external) { Cef.QuitMessageLoop(); }
                }, 300), "Loop task");
                if (external)
                {
                    var watch = Stopwatch.StartNew();
                    while ((!dispatched || handler.ContextThread == 0) && watch.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        Cef.DoMessageLoopWork();
                        Thread.Sleep(1);
                    }
                    Require(handler.Schedules > 0, "External pump schedule");
                }
                else { Cef.RunMessageLoop(); }
                Require(dispatched && handler.ContextThread == owner && app.RegistrationThread == owner, "Loop callback thread");
                Cef.Shutdown();
                Require(handler.IsDisposed && Cef.IsShutdown, "Loop shutdown");
                File.WriteAllText(Path.Combine(output, "loop.json"), System.Text.Json.JsonSerializer.Serialize(
                    new { external, scheduled = handler.Schedules > 0, initialized = true, shutdown = Cef.IsShutdown }));
                return 0;
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(output, "loop-error.txt"), error.ToString());
                return 1;
            }
        }
    }
}
