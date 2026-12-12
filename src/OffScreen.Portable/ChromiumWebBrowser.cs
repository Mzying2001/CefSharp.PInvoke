using Backend.Cef;
using Backend.Platform;
using CefSharp.Core;
using CefSharp.DevTools;
using CefSharp.DevTools.Page;
using CefSharp.PInvoke;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.OffScreen
{
    /// <summary>A portable OffScreen browser with navigation and DevTools byte screenshots.</summary>
    public sealed class ChromiumWebBrowser : IDisposable, IAsyncDisposable
    {
        private readonly OffScreenHost host = OffScreenHost.Current;
        private readonly object gate = new();
        private readonly SemaphoreSlim navigationGate = new(1);
        private readonly CancellationTokenSource closing = new();
        private readonly CancellationToken lifetime;
        private readonly CefDevToolsSession devTools;
        internal CefSharpBinding Binding { get; }
        internal CefDownloadCallbacks DownloadCallbacks { get; }
        private Task? disposal;
        private PendingNavigation? pending;
        private int browserId;
        private string address = string.Empty;

        private sealed record PendingNavigation(string Url)
        {
            internal TaskCompletionSource<CefNavigation> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public ChromiumWebBrowser(string address = "") : this(address, null) { }

        public ChromiumWebBrowser(string address, Action<IJavascriptObjectRepository>? configureBinding)
            : this(address, configureBinding, null) { }

        public ChromiumWebBrowser(string address, Action<IJavascriptObjectRepository>? configureBinding, IRequestContext? requestContext)
        {
            lifetime = closing.Token;
            Binding = new CefSharpBinding();
            DownloadCallbacks = new RuntimeDownloads(null, () => DownloadHandler, host.Post).Callbacks;
            devTools = new CefDevToolsSession((method, json) => DevToolsEvent?.Invoke(this, new DevToolsEventArgs(method, json)));
            RequestContext = requestContext;
            try
            {
                configureBinding?.Invoke(Binding.Repository);
                InitialLoad = string.IsNullOrEmpty(address) ? Task.CompletedTask : LoadAsync(address);
            }
            catch { Binding.Dispose(); throw; }
        }

        public IJavascriptObjectRepository JavascriptObjectRepository => Binding.Repository;
        public IRequestHandler? RequestHandler { get; set; }
        public IDownloadHandler? DownloadHandler { get; set; }
        public event EventHandler<DevToolsEventArgs>? DevToolsEvent;
        public IResourceRequestHandlerFactory? ResourceRequestHandlerFactory { get; set; }
        internal IRequestContext? RequestContext { get; }

        internal nint SelectResource(nint browser, nint frame, nint request, bool navigation, bool download, string initiator,
            ref bool disable) => RuntimeResourceRequest.Select(null, RequestHandler, ResourceRequestHandlerFactory, null, browser,
                frame, request, navigation, download, initiator, ref disable);

        internal bool BeforeBrowse(nint browser, nint frame, nint request, bool gesture, bool redirect) =>
            RuntimeResourceRequest.Browse(null, RequestHandler, null, browser, frame, request, gesture, redirect);
        public Task InitialLoad { get; }

        public bool IsBrowserInitialized => Volatile.Read(ref browserId) != 0 && !IsDisposed;

        public bool IsDisposed => lifetime.IsCancellationRequested;

        public string Address => Volatile.Read(ref address);

        public Task StartDownloadAsync(string url)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(url);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!IsBrowserInitialized) { throw new InvalidOperationException("The browser has not been initialized."); }
            return host.StartDownloadAsync(browserId, url);
        }

        public async Task<string> ExecuteDevToolsMethodAsync(string method, string? parametersAsJson = null,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(method);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!IsBrowserInitialized) { throw new InvalidOperationException("The browser has not been initialized."); }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
            return await host.ExecuteDevToolsMethodAsync(devTools, browserId, method, parametersAsJson,
                timeout ?? OffScreenHost.Timeout, linked.Token).ConfigureAwait(false);
        }

        public void Load(string url)
        {
            if (!IsDisposed)
            {
                _ = LoadAsync(url).ContinueWith(task => Trace.TraceError("{0}", task.Exception),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }

        public async Task LoadAsync(string url)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(url);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            await navigationGate.WaitAsync(lifetime).ConfigureAwait(false);
            try
            {
                lifetime.ThrowIfCancellationRequested();
                var loaded = new PendingNavigation(url);
                Volatile.Write(ref pending, loaded);
                if (browserId == 0)
                {
                    Binding.Initialize(url);
                    Volatile.Write(ref browserId, await host.OpenAsync(this, url).ConfigureAwait(false));
                    Binding.Repository.IsBrowserInitialized = true;
                }
                else
                {
                    await host.NavigateAsync(browserId, url).ConfigureAwait(false);
                }
                var navigation = await loaded.Completion.Task.WaitAsync(OffScreenHost.Timeout, lifetime).ConfigureAwait(false);
                if (navigation.Error != null)
                {
                    throw new InvalidOperationException($"Navigation to '{navigation.Url}' failed. {navigation.Error}");
                }
                Volatile.Write(ref address, navigation.Url);
            }
            finally
            {
                Volatile.Write(ref pending, null);
                navigationGate.Release();
            }
        }

        internal void OnNavigation(CefNavigation navigation)
        {
            var request = Volatile.Read(ref pending);
            if (request != null && (navigation.Url != "about:blank" || request.Url == "about:blank"))
            {
                request.Completion.TrySetResult(navigation);
            }
        }

        /// <summary>Evaluates JavaScript in the browser's main frame.</summary>
        public async Task<JavascriptResponse> EvaluateScriptAsync(string script, TimeSpan? timeout = null,
            bool useImmediatelyInvokedFuncExpression = false)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!IsBrowserInitialized)
            {
                throw new InvalidOperationException("The browser has not been initialized.");
            }
            var response = await host.EvaluateAsync(browserId, script ?? string.Empty, timeout,
                useImmediatelyInvokedFuncExpression, lifetime).ConfigureAwait(false);
            return new JavascriptResponse { Success = response.Success, Message = response.Message, Result = response.Result };
        }

        public Task<JavascriptResponse> EvaluateScriptAsPromiseAsync(string script, TimeSpan? timeout = null) =>
            EvaluateScriptAsync("(async function() {\n" + script + "\n})();", timeout);

        public Task<byte[]> CaptureScreenshotAsync(CaptureScreenshotFormat? format = null, int? quality = null, Viewport? viewport = null)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!IsBrowserInitialized)
            {
                throw new InvalidOperationException("The browser has not been initialized.");
            }
            string encoding = format switch
            {
                null or CaptureScreenshotFormat.Png => "png",
                CaptureScreenshotFormat.Jpeg => "jpeg",
                CaptureScreenshotFormat.Webp => "webp",
                _ => throw new ArgumentOutOfRangeException(nameof(format))
            };
            ScreenshotClip? clip = null;
            if (viewport != null)
            {
                if (!(viewport.X >= 0 && viewport.Y >= 0 && viewport.Width > 0 && viewport.Height > 0 &&
                    viewport.X + viewport.Width <= host.Width && viewport.Y + viewport.Height <= host.Height && viewport.Scale == 1))
                {
                    throw new ArgumentOutOfRangeException(nameof(viewport), "The viewport must fit within the host bounds at scale 1.");
                }
                clip = new ScreenshotClip(viewport.X, viewport.Y, viewport.Width, viewport.Height, viewport.Scale);
            }
            return host.CaptureAsync(browserId, encoding, quality, clip, lifetime);
        }

        public void Dispose() => _ = DisposeAsync();

        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                return new ValueTask(disposal ??= CloseAsync());
            }
        }

        private async Task CloseAsync()
        {
            closing.Cancel();
            await navigationGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (browserId != 0)
                {
                    await host.CloseAsync(browserId).WaitAsync(OffScreenHost.Timeout).ConfigureAwait(false);
                }
            }
            finally
            {
                Binding.Dispose();
                navigationGate.Release();
                closing.Dispose();
            }
        }
    }
}
