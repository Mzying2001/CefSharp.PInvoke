using Backend.Cef;
using Backend.Platform;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.OffScreen
{
    /// <summary>Owns the Linux CEF process lifecycle for the portable OffScreen subset.</summary>
    public sealed class OffScreenHost
    {
        private static OffScreenHost? active;
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        internal static OffScreenHost Current => Volatile.Read(ref active) ??
            throw new InvalidOperationException("Run the browser inside OffScreenHost.Run.");

        private readonly ConcurrentDictionary<int, ChromiumWebBrowser> browsers = new();
        private readonly OffScreenSession session;

        private OffScreenHost(Action<Action> dispatch, string profilePath, string logPath, bool headless, int width, int height)
        {
            Width = width;
            Height = height;
            var helperPids = new ConcurrentDictionary<int, byte>();
            var callbacks = new CefHostCallbacks(dispatch, () => helperPids.Keys, width, height, null)
            {
                ScaleFactor = 1,
                Navigation = navigation =>
                {
                    if (browsers.TryGetValue(navigation.BrowserId, out var browser))
                    {
                        browser.OnNavigation(navigation);
                    }
                },
                BrowserClosed = id => browsers.TryRemove(id, out _)
            };
            string helper = Path.Combine(AppContext.BaseDirectory, "Backend.Subprocess");
            session = OffScreenSession.Initialize(callbacks, profilePath, logPath, helper,
                ready => helperPids.TryAdd(ready.ProcessId, 0), error => System.Diagnostics.Trace.TraceError("{0}", error),
                switches: new (string, string?)[] { ("no-zygote", null), ("ozone-platform", headless ? "headless" : "x11") });
        }

        internal int Width { get; }
        internal int Height { get; }

        /// <summary>Owns CEF on the process main thread and returns the CEF subprocess exit code when applicable.</summary>
        public static int Run(string profilePath, string logPath, Func<Task> application, bool headless = false,
            int width = 1366, int height = 768)
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                throw new PlatformNotSupportedException("This OffScreen host requires Linux x64.");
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

            using var queue = new BlockingCollection<Action>();
            var host = new OffScreenHost(queue.Add, profilePath, logPath, headless, width, height);
            Volatile.Write(ref active, host);
            try
            {
                Task run = RunApplicationAsync();
                _ = run.ContinueWith(_ => queue.CompleteAdding(), TaskScheduler.Default);
                foreach (Action action in queue.GetConsumingEnumerable())
                {
                    action();
                }
                run.GetAwaiter().GetResult();
                return 0;
            }
            finally
            {
                Volatile.Write(ref active, null);
            }

            async Task RunApplicationAsync()
            {
                try
                {
                    await host.session.UiReady.WaitAsync(Timeout).ConfigureAwait(false);
                    await application().ConfigureAwait(false);
                }
                finally
                {
                    await host.session.StopAsync(Timeout).ConfigureAwait(false);
                }
            }
        }

        internal async Task<int> OpenAsync(ChromiumWebBrowser browser)
        {
            int id = await session.CreateOffScreenBrowserAsync("about:blank").ConfigureAwait(false);
            browsers.TryAdd(id, browser);
            return id;
        }

        internal Task NavigateAsync(int id, string url) => session.LoadAsync(id, url);

        internal Task<byte[]> CaptureAsync(int id, string format, int? quality, ScreenshotClip? clip, CancellationToken token) =>
            session.CaptureScreenshotAsync(id, format, quality, clip, token);

        internal Task CloseAsync(int id) => session.CloseBrowserAsync(id);

    }
}
