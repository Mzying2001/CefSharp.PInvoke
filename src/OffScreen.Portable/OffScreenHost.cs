using Backend.Cef;
using Backend.Platform;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.OffScreen
{
    /// <summary>Owns the CEF process lifecycle for the portable OffScreen subset.</summary>
    public sealed class OffScreenHost
    {
        private static OffScreenHost? active;
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        internal static OffScreenHost Current => Volatile.Read(ref active) ??
            throw new InvalidOperationException("Run the browser inside OffScreenHost.Run.");

        private readonly ConcurrentDictionary<int, ChromiumWebBrowser> browsers = new();
        private readonly OffScreenSession session;

        private OffScreenHost(Action<Action> dispatch, string profilePath, string logPath, bool headless, int width, int height,
            MacMessageLoop? macLoop = null)
        {
            Width = width;
            Height = height;
            var helperPids = new ConcurrentDictionary<int, byte>();
            var callbacks = new CefHostCallbacks(dispatch, () => helperPids.Keys, width, height, null)
            {
                ScaleFactor = 1,
                Navigation = navigation =>
                {
                    Trace.TraceInformation("CEF navigation completed for browser {0}: HTTP {1}. Error: {2}",
                        navigation.BrowserId, navigation.StatusCode, navigation.Error);
                    if (browsers.TryGetValue(navigation.BrowserId, out var browser))
                    {
                        browser.OnNavigation(navigation);
                    }
                },
                BrowserClosed = id => browsers.TryRemove(id, out _)
            };
            string? helper = macLoop == null ? Path.Combine(AppContext.BaseDirectory, "Backend.Subprocess") : null;
            session = OffScreenSession.Initialize(callbacks, profilePath, logPath, helper,
                ready =>
                {
                    helperPids.TryAdd(ready.ProcessId, 0);
                    Trace.TraceInformation("CEF renderer {0} is ready for browser {1}.", ready.ProcessId, ready.BrowserId);
                },
                error => Trace.TraceError("{0}", error),
                switches: macLoop == null ? new Dictionary<string, string?>
                {
#if !CEF_NATIVE_CHILD
                    ["no-zygote"] = null,
#endif
                    ["ozone-platform"] = headless ? "headless" : "x11"
                } : null,
#if CEF_NATIVE_CHILD
                noSandbox: false,
#endif
                macLoop: macLoop);
        }

        internal int Width { get; }
        internal int Height { get; }

        public static IRequestContext CreateRequestContext(Core.RequestContextSettings? settings = null, IRequestContextHandler? handler = null) =>
            new Core.RequestContext(Current.session.ContextReferences, settings ?? new Core.RequestContextSettings(), handler);

        public static IRequestContext CreateSharedRequestContext(IRequestContext other, IRequestContextHandler? handler = null) =>
            new Core.RequestContext(Current.session.ContextReferences, other, handler);

        public static IRequestContext? GetGlobalRequestContext() => Core.RequestContext.Global(Current.session.ContextReferences);

        /// <summary>Owns CEF on the process main thread and returns the CEF subprocess exit code when applicable.</summary>
        public static int Run(string profilePath, string logPath, Func<Task> application, bool headless = false,
            int width = 1366, int height = 768)
        {
            bool mac = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            bool linux = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
            if (!linux && !mac)
            {
                throw new PlatformNotSupportedException("This OffScreen host requires Linux x64 or macOS arm64.");
            }
            int exitCode = CefProcess.ExecuteProcess();
            if (exitCode != CefProcess.BrowserProcess)
            {
                return exitCode;
            }
            ArgumentNullException.ThrowIfNull(application);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
            if (active != null)
            {
                throw new InvalidOperationException("An OffScreen host already runs in this process.");
            }
            if (mac)
            {
                MacMessageLoop.Run(loop =>
                {
                    var owner = new OffScreenHost(loop.Dispatch, profilePath, logPath, headless, width, height, loop);
                    var appKitReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    loop.Dispatch(() => appKitReady.SetResult());
                    return RunApplicationAsync(owner, appKitReady.Task);
                });
                return 0;
            }

            using var queue = new BlockingCollection<Action>();
            var host = new OffScreenHost(queue.Add, profilePath, logPath, headless, width, height);
            Task run = RunApplicationAsync(host);
            _ = run.ContinueWith(_ => queue.CompleteAdding(), TaskScheduler.Default);
            foreach (Action action in queue.GetConsumingEnumerable())
            {
                action();
            }
            run.GetAwaiter().GetResult();
            return 0;

            async Task RunApplicationAsync(OffScreenHost owner, Task? appKitReady = null)
            {
                Volatile.Write(ref active, owner);
                try
                {
                    if (appKitReady != null)
                    {
                        await appKitReady.WaitAsync(Timeout).ConfigureAwait(false);
                    }
                    await owner.session.UiReady.WaitAsync(Timeout).ConfigureAwait(false);
                    await application().ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        await owner.session.StopAsync(Timeout).ConfigureAwait(false);
                        Trace.TraceInformation("CEF Shutdown completed with {0} callback roots.", CefCallbackObject.LiveCount);
                    }
                    finally
                    {
                        Volatile.Write(ref active, null);
                    }
                }
            }
        }

        internal Task<int> OpenAsync(ChromiumWebBrowser browser, string url) =>
            session.CreateOffScreenBrowserAsync(url, id => browsers.TryAdd(id, browser), browser.Binding,
                Core.RequestContext.Acquire(browser.RequestContext), browser.SelectResource, browser.BeforeBrowse, browser.DownloadCallbacks);

        internal Task Post(Action action) => session.Post(action);

        internal Task StartDownloadAsync(int id, string url) => session.StartDownloadAsync(id, url);

        internal Task<string> ExecuteDevToolsMethodAsync(CefDevToolsSession tools, int id, string method, string? parameters,
            TimeSpan timeout, CancellationToken token) => session.ExecuteDevToolsMethodAsync(tools, id, method, parameters, timeout, token);

        internal Task NavigateAsync(int id, string url) => session.LoadAsync(id, url);

        internal Task<ScriptEvaluation> EvaluateAsync(int id, string script, TimeSpan? timeout, bool useIife,
            CancellationToken token) => session.EvaluateWhenReadyAsync(id, script, timeout, useIife, Timeout, token);

        internal Task<byte[]> CaptureAsync(int id, string format, int? quality, ScreenshotClip? clip, CancellationToken token) =>
            session.CaptureScreenshotAsync(id, format, quality, clip, token);

        internal Task CloseAsync(int id) => session.CloseBrowserAsync(id);

    }
}
