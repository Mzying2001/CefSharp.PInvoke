#nullable enable
using CefSharp;
using CefSharp.Callback;
using CefSharp.Handler;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed class ResourceFixture
{
    internal static void Repeat(Action complete, string name)
    {
        try { complete(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("Repeated completion accepted: " + name);
    }

    private const string Body = "one-two-three";
    private static readonly byte[] BodyBytes = Encoding.UTF8.GetBytes(Body);
    private readonly TestResource rangeResource = new(known: true);
    private readonly TestResource legacyResource = new(legacy: true);
    private readonly TestResource aborted = new(legacy: true, abort: true);
    private readonly TestResource unknown = new TestResource(defer: true);
    private readonly TestResource navigation = new TestResource(defer: true);
    private readonly TestResource closing = new TestResource(defer: true);

    internal sealed class Factory : IResourceRequestHandlerFactory
    {
        public bool HasHandlers => true;
        public IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser control, IBrowser browser, IFrame frame,
            IRequest request, bool navigation, bool download, string initiator, ref bool disable)
        {
            string path = new Uri(request.Url).AbsolutePath;
            if (path is not ("/resource-known" or "/factory-resource")) { return null; }
            disable = true;
            return new ResourceSelection(new ByteArrayResourceHandler("text/plain", Encoding.UTF8.GetBytes("factory")));
        }
    }

    internal sealed class ContextHandler : RequestContextHandler
    {
        internal readonly TaskCompletionSource<bool> Initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void OnRequestContextInitialized(IRequestContext requestContext) =>
            Initialized.TrySetResult(!requestContext.IsGlobal);

        protected override IResourceRequestHandler? GetResourceRequestHandler(IBrowser browser, IFrame frame, IRequest request,
            bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
        {
            if (new Uri(request.Url).AbsolutePath is "/resource-known" or "/factory-resource")
                return new ResourceSelection(new ByteArrayResourceHandler("text/plain", Encoding.UTF8.GetBytes("unexpected context")));
            if (new Uri(request.Url).AbsolutePath != "/context-resource") { return null; }
            var snapshot = browser.GetAllFrames();
            try
            {
                using var found = browser.GetFrameByIdentifier(frame.Identifier);
                Require(browser.GetHost() != null && found?.IsMain == true &&
                    browser.GetFrameNames().Count == snapshot.Count && browser.GetFrameIdentifiers().Contains(frame.Identifier),
                    "Request context browser frame view");
            }
            finally
            {
                foreach (var item in snapshot) { item.Dispose(); }
            }
            disableDefaultHandling = true;
            return new ResourceSelection(new ByteArrayResourceHandler("text/plain", BodyBytes));
        }
    }

    internal sealed class SchemeFactory : ISchemeHandlerFactory
    {
        public IResourceHandler? Create(IBrowser browser, IFrame frame, string schemeName, IRequest request) =>
            new Uri(request.Url).AbsolutePath switch
            {
                "/scheme-resource" => new TestResource(known: true),
                "/context-resource" or "/resource-known" => new ByteArrayResourceHandler("text/plain", Encoding.UTF8.GetBytes("unexpected scheme")),
                _ => null
            };
    }

    internal static async Task RegisterAsync(string url, IRequestContext context, ContextHandler handler)
    {
        Require(await Await(handler.Initialized.Task), "Independent request context did not initialize");
        var origin = new Uri(url);
        Require(context.RegisterSchemeHandlerFactory(origin.Scheme, origin.Host, new SchemeFactory()), "Scheme factory registration");
    }

    internal IResourceRequestHandler Select(string path) => new ResourceSelection(path switch
    {
        "/resource-unknown" => unknown,
        "/resource-range" => rangeResource,
        "/resource-known" => new TestResource(known: true),
        "/resource-failure" => new TestResource(fail: true),
        "/resource-legacy" => legacyResource,
        "/resource-abort" => aborted,
        "/resource-navigation" => navigation,
        "/resource-close" => closing,
        _ => null
    });

    internal async Task<Dictionary<string, object>> VerifyAsync(Func<string, Task<JavascriptResponse>> evaluate, Func<Task> navigate)
    {
        var result = evaluate("""
            const read = async path => {
                try { return await (await fetch(path)).text(); }
                catch { return 'failed'; }
            };
            return JSON.stringify(await Promise.all([
                read('/resource-known'), read('/resource-unknown'), read('/resource-legacy'), read('/resource-failure'),
                read('/context-resource'), read('/scheme-resource')
            ]));
            """);
        var paused = await Await(unknown.Started.Task);
        await Task.Delay(50);
        Require(Volatile.Read(ref unknown.Reads) == 1 && !result.IsCompleted, "Reads advanced before continuation");
        paused.Resume();
        var response = await Await(result);
        const string expected = "[\"" + Body + "\",\"" + Body + "\",\"" + Body + "\",\"failed\",\"" + Body + "\",\"" + Body + "\"]";
        Require(response.Success && response.Result as string == expected, "Resource responses " + response.Result + " " + response.Message);
        Require(legacyResource.Processed && legacyResource.LegacyReads > 1, "Legacy request/read fallback");
        var abort = await evaluate("""
            try { await (await fetch('/resource-abort')).text(); return false; }
            catch { return true; }
            """);
        Require(abort.Result is true && aborted.Processed && aborted.LegacyReads == 0, "Legacy cancellation");
        Require(unknown.Reads >= 3, "Resource was not delivered in multiple reads");
        var selected = await evaluate("return await (await fetch('/factory-resource')).text();");
        Require(selected.Result as string == "factory", "Control factory priority: " + selected.Result);
        var range = await evaluate("return await (await fetch('/resource-range', {headers:{Range:'bytes=4-'}})).text();");
        Require(range.Success && range.Result as string == "two-three", "Resource skip: " + range.Result);
        Require(await Await(rangeResource.Skipped.Task), "Skip callback release");
        await StartPending(evaluate, navigation, "/resource-navigation", abortOnPageHide: true);
        await navigate();
        await VerifyCancelled(navigation);
        return new Dictionary<string, object>
        {
            ["body"] = expected, ["range"] = range.Result!, ["factory"] = selected.Result!, ["backpressure"] = true, ["navigationCancelled"] = true
        };
    }

    internal async Task VerifyCloseAsync(Func<string, Task<JavascriptResponse>> evaluate, Func<Task> close)
    {
        await StartPending(evaluate, closing, "/resource-close");
        await close();
        await VerifyCancelled(closing);
    }

    private static async Task StartPending(Func<string, Task<JavascriptResponse>> evaluate, TestResource resource, string path,
        bool abortOnPageHide = false)
    {
        string cancel = abortOnPageHide ? "addEventListener('pagehide', () => controller.abort(), { once: true });" : string.Empty;
        var result = await Await(evaluate("const controller = new AbortController();" + cancel +
            "void fetch('" + path + "', { signal: controller.signal }).then(r => r.text()).catch(() => {}); return true;"));
        Require(result.Success && result.Result is true, "Pending resource script: " + result.Message);
        await Await(resource.Started.Task);
    }

    private static async Task VerifyCancelled(TestResource resource)
    {
        await Await(resource.Cancelled.Task, "Resource was not cancelled.");
        await Await(resource.Disposed.Task, "Cancelled resource was not disposed.");
        (await resource.Started.Task).CompleteAfterCancel();
        Require(resource.Reads == 1, "Cancelled resource read resumed");
    }

    private static async Task<T> Await<T>(Task<T> task, string message = "Resource callback did not complete.")
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(7))) != task)
        {
            throw new TimeoutException(message);
        }
        return await task;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private sealed class ResourceSelection(IResourceHandler? handler) : ResourceRequestHandler
    {
        protected override IResourceHandler? GetResourceHandler(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request) => handler;
    }

    private sealed class PausedRead(Stream output, IResourceReadCallback callback)
    {
        internal void Resume()
        {
            output.Write(BodyBytes, 0, 4);
            Require(!callback.IsDisposed, "Premature read disposal");
            callback.Continue(4);
            Repeat(() => callback.Continue(4), "read");
            Require(callback.IsDisposed, "Pending read callback");
            callback.Dispose();
        }
        internal void CompleteAfterCancel() => callback.Continue(0);
    }

    private sealed class TestResource(bool known = false, bool defer = false, bool fail = false, bool legacy = false, bool abort = false) : IResourceHandler
    {
        private int cursor;
        internal int Reads, LegacyReads;
        internal bool Processed;
        internal readonly TaskCompletionSource<bool> Skipped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<PausedRead> Started = new TaskCompletionSource<PausedRead>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<bool> Disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Open(IRequest request, out bool handleRequest, ICallback callback)
        {
            handleRequest = !legacy;
            return !legacy;
        }

        public bool ProcessRequest(IRequest request, ICallback callback)
        {
            Require(!callback.IsDisposed, "Premature legacy disposal");
            if (abort) { callback.Cancel(); }
            else { callback.Continue(); }
            Processed = callback.IsDisposed;
            Repeat(abort ? callback.Continue : callback.Cancel, "legacy");
            callback.Dispose();
            return true;
        }

        public void GetResponseHeaders(IResponse response, out long responseLength, out string? redirectUrl)
        {
            Require(!response.IsReadOnly, "Mutable resource response");
            response.StatusCode = 200;
            response.StatusText = "OK";
            response.MimeType = "text/plain";
            response.Charset = "utf-8";
            response.SetHeaderByName("Cache-Control", "no-store", true);
            Require(response.GetHeaderByName("Cache-Control") == "no-store" && response.StatusText == "OK" &&
                response.MimeType == "text/plain" && response.Charset == "utf-8", "Resource response fields");
            responseLength = known ? BodyBytes.Length : -1;
            redirectUrl = null;
        }

        public bool Skip(long bytesToSkip, out long bytesSkipped, IResourceSkipCallback callback)
        {
            long count = Math.Min(bytesToSkip, BodyBytes.Length - cursor);
            cursor += (int)count;
            bytesSkipped = 0;
            if (count <= 0) { return false; }
            _ = Task.Run(async () =>
            {
                await Task.Delay(20);
                try
                {
                    using (callback)
                    {
                        bool pending = !callback.IsDisposed;
                        callback.Continue(count);
                        Repeat(() => callback.Continue(count), "skip");
                        Skipped.TrySetResult(pending && callback.IsDisposed);
                    }
                }
                catch (Exception error) { Skipped.TrySetException(error); }
            });
            return true;
        }

        public bool Read(Stream dataOut, out int bytesRead, IResourceReadCallback callback)
        {
            if (legacy) { bytesRead = -1; return false; }
            Interlocked.Increment(ref Reads);
            if (fail) { bytesRead = -2; return false; }
            if (defer && cursor == 0)
            {
                cursor = 4;
                bytesRead = 0;
                Started.TrySetResult(new PausedRead(dataOut, callback));
                return true;
            }
            return ReadChunk(dataOut, out bytesRead);
        }

        public bool ReadResponse(Stream dataOut, out int bytesRead, ICallback callback)
        {
            LegacyReads++;
            return ReadChunk(dataOut, out bytesRead);
        }

        private bool ReadChunk(Stream output, out int count)
        {
            count = Math.Min(4, Math.Min((int)output.Length, BodyBytes.Length - cursor));
            if (count == 0) { return false; }
            output.Write(BodyBytes, cursor, count);
            cursor += count;
            return true;
        }

        public void Cancel() => Cancelled.TrySetResult(true);
        public void Dispose() => Disposed.TrySetResult(true);
    }
}
