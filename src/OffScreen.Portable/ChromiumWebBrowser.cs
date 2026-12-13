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
    /// <summary>Provides windowless navigation, JavaScript evaluation and DevTools access inside a portable <see cref="OffScreenHost"/>.</summary>
    public sealed class ChromiumWebBrowser : IDisposable, IAsyncDisposable
    {
        private readonly OffScreenHost host = OffScreenHost.Current;
        private readonly object gate = new();
        private readonly SemaphoreSlim navigationGate = new(1);
        private readonly CancellationTokenSource closing = new();
        private readonly CancellationToken lifetime;
        private readonly CefDevToolsSession devTools;

        /// <summary>Gets the binding bridge passed to the browser session to handle renderer requests for registered .NET objects.</summary>
        internal CefSharpBinding Binding { get; }

        /// <summary>Gets the CEF callbacks that forward download decisions and updates to the current <see cref="DownloadHandler"/>.</summary>
        internal CefDownloadCallbacks DownloadCallbacks { get; }

        private Task? disposal;
        private PendingNavigation? pending;
        private int browserId;
        private string address = string.Empty;

        private sealed record PendingNavigation(string Url)
        {
            internal TaskCompletionSource<CefNavigation> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>Creates a browser using the global request context and optionally starts navigation.</summary>
        /// <param name="address">The initial URL. An empty string defers browser creation until the first navigation.</param>
        public ChromiumWebBrowser(string address = "") : this(address, null) { }

        /// <summary>Creates a browser with optional JavaScript bindings and starts navigation when an address is supplied.</summary>
        /// <param name="address">The initial URL. An empty string defers browser creation.</param>
        /// <param name="configureBinding">An optional callback for registering .NET objects before navigation starts.</param>
        public ChromiumWebBrowser(string address, Action<IJavascriptObjectRepository>? configureBinding)
            : this(address, configureBinding, null) { }

        /// <summary>Creates an OffScreen browser wrapper with optional JavaScript bindings and a request context.</summary>
        /// <param name="address">The initial URL. An empty string defers browser creation.</param>
        /// <param name="configureBinding">An optional callback for registering .NET objects before navigation starts.</param>
        /// <param name="requestContext">The request context, or <see langword="null"/> to use the global context.</param>
        /// <remarks>Create the browser inside the application delegate passed to <see cref="OffScreenHost.Run"/>.</remarks>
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

        /// <summary>Gets the repository of .NET objects that pages can bind to JavaScript.</summary>
        public IJavascriptObjectRepository JavascriptObjectRepository => Binding.Repository;

        /// <summary>Gets or sets the handler for navigation and resource request callbacks.</summary>
        public IRequestHandler? RequestHandler { get; set; }

        /// <summary>Gets or sets the handler for download decisions and updates.</summary>
        public IDownloadHandler? DownloadHandler { get; set; }

        /// <summary>Occurs when CEF reports a DevTools protocol event for this browser.</summary>
        public event EventHandler<DevToolsEventArgs>? DevToolsEvent;

        /// <summary>Gets or sets the factory that can provide resource request handlers.</summary>
        public IResourceRequestHandlerFactory? ResourceRequestHandlerFactory { get; set; }

        /// <summary>Gets the request context to use when the native browser is created, or <see langword="null"/> for the global context.</summary>
        internal IRequestContext? RequestContext { get; }

        internal nint SelectResource(nint browser, nint frame, nint request, bool navigation, bool download, string initiator,
            ref bool disable) => RuntimeResourceRequest.Select(null, RequestHandler, ResourceRequestHandlerFactory, null, browser,
                frame, request, navigation, download, initiator, ref disable);

        internal bool BeforeBrowse(nint browser, nint frame, nint request, bool gesture, bool redirect) =>
            RuntimeResourceRequest.Browse(null, RequestHandler, null, browser, frame, request, gesture, redirect);

        /// <summary>Gets the task for the navigation started by the constructor, or a completed task when the initial address was empty.</summary>
        public Task InitialLoad { get; }

        /// <summary>Gets whether CEF has created the native browser and disposal has yet to begin.</summary>
        public bool IsBrowserInitialized => Volatile.Read(ref browserId) != 0 && !IsDisposed;

        /// <summary>Gets whether browser disposal has started.</summary>
        public bool IsDisposed => lifetime.IsCancellationRequested;

        /// <summary>Gets the final URL of the most recent successful navigation initiated by this wrapper, or an empty string before that navigation finishes.</summary>
        public string Address => Volatile.Read(ref address);

        /// <summary>Asks CEF to start downloading a URL.</summary>
        /// <param name="url">The URL of the resource to download.</param>
        /// <returns>A task that completes when the download request has been sent to CEF.</returns>
        /// <remarks>Use <see cref="DownloadHandler"/> to observe progress and completion.</remarks>
        /// <exception cref="InvalidOperationException">The native browser has yet to be created.</exception>
        public Task StartDownloadAsync(string url)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(url);
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (!IsBrowserInitialized) { throw new InvalidOperationException("The browser has not been initialized."); }
            return host.StartDownloadAsync(browserId, url);
        }

        /// <summary>Sends a DevTools protocol command and waits for its result.</summary>
        /// <param name="method">The DevTools method name, including its domain.</param>
        /// <param name="parametersAsJson">A JSON object containing method parameters, or <see langword="null"/> for a command with no parameters.</param>
        /// <param name="timeout">The maximum wait for the result. The default is 30 seconds.</param>
        /// <param name="cancellationToken">A token that cancels the wait.</param>
        /// <returns>A task whose result is the JSON returned by DevTools.</returns>
        /// <exception cref="InvalidOperationException">The native browser has yet to be created.</exception>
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

        /// <summary>Starts a navigation and sends failures to the trace log.</summary>
        /// <param name="url">The URL to navigate to.</param>
        /// <remarks>Use <see cref="LoadAsync"/> to await the navigation and observe failures directly.</remarks>
        public void Load(string url)
        {
            if (!IsDisposed)
            {
                _ = LoadAsync(url).ContinueWith(task => Trace.TraceError("{0}", task.Exception),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }

        /// <summary>Creates the native browser on the first call and navigates the main frame to a URL.</summary>
        /// <param name="url">The URL to navigate to.</param>
        /// <returns>A task that completes when CEF reports the main frame navigation result.</returns>
        /// <remarks>Navigation requests from this wrapper are processed one at a time.</remarks>
        /// <exception cref="InvalidOperationException">CEF reported a navigation error.</exception>
        /// <exception cref="TimeoutException">CEF did not report a navigation result within 30 seconds.</exception>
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
        /// <param name="script">The JavaScript source to execute.</param>
        /// <param name="timeout">The optional evaluation timeout.</param>
        /// <param name="useImmediatelyInvokedFuncExpression">Whether to wrap the script in an immediately invoked function expression.</param>
        /// <returns>A task whose result contains the evaluation status, value or error message.</returns>
        /// <exception cref="InvalidOperationException">The native browser has yet to be created.</exception>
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

        /// <summary>Runs a script inside an async function and waits for its promise to settle.</summary>
        /// <param name="script">The body of the async function. Use a return statement to send a value back.</param>
        /// <param name="timeout">The optional evaluation timeout.</param>
        /// <returns>A task whose result contains the resolved value or an error.</returns>
        public Task<JavascriptResponse> EvaluateScriptAsPromiseAsync(string script, TimeSpan? timeout = null) =>
            EvaluateScriptAsync("(async function() {\n" + script + "\n})();", timeout);

        /// <summary>Captures an encoded screenshot of the windowless browser.</summary>
        /// <param name="format">The image format. PNG is used by default.</param>
        /// <param name="quality">The optional compression quality for formats that accept it.</param>
        /// <param name="viewport">An optional clip within the host viewport at scale 1.</param>
        /// <returns>A task whose result contains the encoded image bytes.</returns>
        /// <exception cref="ArgumentOutOfRangeException">The format is unsupported or the clip lies outside the host viewport or uses a different scale.</exception>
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

        /// <summary>Starts asynchronous browser shutdown. Use <see cref="DisposeAsync"/> to wait for the browser to close.</summary>
        public void Dispose() => _ = DisposeAsync();

        /// <summary>Cancels pending operations, closes the native browser and releases the JavaScript bindings.</summary>
        /// <returns>A task that completes when browser shutdown and binding disposal finish.</returns>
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
