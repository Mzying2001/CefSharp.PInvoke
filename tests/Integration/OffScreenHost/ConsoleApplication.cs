#nullable enable
using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using System;
using System.Threading;
using System.Threading.Tasks;

// Console fixtures share only public CefSharp APIs with package consumers.
internal class ConsoleApplication : BrowserProcessHandler
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override void OnContextInitialized() => ready.TrySetResult();

    internal static int Run(CefSettings settings, Func<Task> application) =>
        new ConsoleApplication().RunApplication(settings, application);

    internal int RunApplication(CefSettings settings, Func<Task> application, IApp? app = null)
    {
        if (Thread.CurrentThread.IsThreadPoolThread || Cef.IsShutdown)
        {
            throw new InvalidOperationException("Run once on the process main thread.");
        }

        bool mac = OperatingSystem.IsMacOS();
        settings.WindowlessRenderingEnabled = true;
        settings.ExternalMessagePump = mac;
        settings.MultiThreadedMessageLoop = !mac;
        CefSharpSettings.ShutdownOnExit = false;
        app ??= new DefaultApp(this, settings.CefCustomSchemes);
        if (!Cef.Initialize(settings, true, app)) { return (int)Cef.GetExitCode(); }
        try
        {
            var work = Task.Run(async () =>
            {
                try
                {
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    await application();
                }
                finally
                {
                    if (mac) { await Cef.UIThreadTaskFactory.StartNew(Cef.QuitMessageLoop); }
                }
            });
            if (mac) { Cef.RunMessageLoop(); }
            work.GetAwaiter().GetResult();
            return 0;
        }
        finally { Cef.Shutdown(); }
    }
}
