#nullable enable
using CefSharp;
using CefSharp.Handler;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

internal sealed class RequestFixture(Func<bool>? onIo = null) : RequestHandler
{
    private sealed class DenyCookies : ICookieAccessFilter
    {
        internal bool Sent, Saved;
        public bool CanSendCookie(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request, Cookie cookie)
        {
            Sent |= cookie.Name == "outgoing";
            return false;
        }
        public bool CanSaveCookie(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request, IResponse response, Cookie cookie)
        {
            Saved = cookie.Name == "blocked";
            return false;
        }
    }

    internal bool MainNavigation;
    internal bool AllowCredentials { get; set; }
    internal int Credentials;

    protected override bool GetAuthCredentials(IWebBrowser control, IBrowser browser, string originUrl,
        bool isProxy, string host, int port, string realm, string scheme, IAuthCallback callback)
    {
        if (isProxy || host != "127.0.0.1" || realm != "loopback" || callback.IsDisposed ||
            !string.Equals(scheme, "basic", StringComparison.OrdinalIgnoreCase)) return false;
        CheckThread();
        using (callback)
        {
            if (AllowCredentials) callback.Continue("user", "pass");
            else callback.Cancel();
            if (callback.IsDisposed) System.Threading.Interlocked.Increment(ref Credentials);
            ResourceFixture.Repeat(callback.Cancel, "auth");
        }
        return true;
    }

    private readonly UppercaseFilter chunks = new(true);
    internal async Task VerifyFilterAsync(Func<string, Task<JavascriptResponse>> evaluate)
    {
        var response = await evaluate("""
            const text = await (await fetch('/request-chunks')).text();
            return text === 'ABC'.repeat(65536) + '!' || [text.length,text.indexOf('!'),text.slice(-8)].join('/');
            """);
        Require(response.Result is true && chunks.Initialized && chunks.Blocks > 1 && chunks.Flushed,
            $"Filter chunks {response.Result}/{chunks.Initialized}/{chunks.Blocks}/{chunks.Flushed}");
    }

    internal readonly TaskCompletionSource<bool> ProtocolBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource<bool> TabBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override bool OnOpenUrlFromTab(IWebBrowser control, IBrowser browser, IFrame frame, string url,
        WindowOpenDisposition disposition, bool userGesture)
    {
        TabBlocked.TrySetResult(frame.IsMain && url.EndsWith("/probe-tab", StringComparison.Ordinal) &&
            Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
        return true;
    }

    private readonly ConcurrentQueue<string> events = new();
    private readonly ConcurrentDictionary<string, ulong> ids = new();
    private readonly DenyCookies filter = new();
    private readonly ConcurrentDictionary<string, UrlRequestStatus> completed = new ConcurrentDictionary<string, UrlRequestStatus>();
    private readonly ConcurrentDictionary<int, byte> threads = new ConcurrentDictionary<int, byte>();
    private readonly Func<bool>? currentThreadIsIo = onIo;
    internal ResourceFixture Resources { get; } = new ResourceFixture();

    protected override IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser browserControl, IBrowser browser, IFrame frame,
        IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
    {
        string path = Path(request);
        if (isNavigation && frame.IsMain && request.Url.EndsWith("?network=1", StringComparison.Ordinal))
            MainNavigation = !isDownload && request.IsReadOnly;
        if (request.Url.StartsWith("probe-denied:", StringComparison.Ordinal)) return new ResourceHandler(this);
        if (currentThreadIsIo != null && path.StartsWith("/request-", StringComparison.Ordinal))
        {
            Require(browserControl != null && browserControl.GetBrowser().Identifier == browser.Identifier,
                "Request handler did not receive the initiating control and browser.");
        }
        if (path.StartsWith("/resource-", StringComparison.Ordinal))
        {
            disableDefaultHandling = true;
            return Resources.Select(path);
        }
        if (!path.StartsWith("/request-", StringComparison.Ordinal)) { return null; }
        CheckThread();
        if (path == "/request-delayed")
        {
            var frames = browser.GetAllFrames();
            try
            {
                using var lookup = browser.GetFrameByIdentifier(frame.Identifier);
                CheckReadOnly(() => request.Method = "POST");
                CheckReadOnly(() => request.Headers.Add("X-Test", "value"));
                Require(browser.GetHost() != null && browser.GetFrameIdentifiers().Contains(frame.Identifier) && lookup?.IsMain == true &&
                    browser.GetFrameNames().Count == frames.Count && browser.GetFrameCount() == frames.Count,
                    "Request callback frame snapshot");
            }
            finally
            {
                foreach (var item in frames) { item.Dispose(); }
            }
        }
        Require(request.IsReadOnly && browser.Identifier > 0 && frame.IsMain, "Request selector arguments");
        ids[path] = request.Identifier;
        return new ResourceHandler(this);
    }

    internal async Task<Dictionary<string, object>> VerifyAsync(Func<string, Task<JavascriptResponse>> evaluate)
    {
        var filtered = await evaluate("""
            document.cookie = 'outgoing=test; Path=/';
            try {
                const body = await (await fetch('/request-cookie', {cache:'no-store'})).text();
                return body === 'none' && !document.cookie.includes('blocked=');
            } finally { document.cookie = 'outgoing=; Max-Age=0; Path=/'; }
            """);
        Require(filtered.Success && filtered.Result is true && filter.Sent && filter.Saved, "Cookie access filter");
        var result = await evaluate("""
            const fetchText = async path => {
                try { return await (await fetch(path, {cache:'no-store'})).text(); }
                catch { return 'failed'; }
            };
            return JSON.stringify(await Promise.all([
                fetchText('/request-redirect'), fetchText('/request-delayed'),
                fetchText('/request-cancel'), fetchText('/request-failure'), fetchText('/request-filter')
            ]));
            """);
        const string expected = "[\"redirected\",\"continued\",\"failed\",\"failed\",\"FILTER BODY\"]";
        Require(result.Success && result.Result as string == expected, "Request outcomes " + result.Result + " " + result.Message);
        for (int i = 0; i < 100 && (!completed.ContainsKey("/request-final") || !completed.ContainsKey("/request-delayed") ||
                !completed.ContainsKey("/request-cancel") || !completed.ContainsKey("/request-failure")); ++i) { await Task.Delay(20); }
        Require(completed.TryGetValue("/request-final", out var redirect) && redirect == UrlRequestStatus.Success, "Redirect completion");
        Require(completed.TryGetValue("/request-delayed", out var resume) && resume == UrlRequestStatus.Success, "Continue completion");
        Require(completed.TryGetValue("/request-cancel", out var cancel) && cancel != UrlRequestStatus.Success, "Cancel completion");
        Require(completed.TryGetValue("/request-failure", out var failure) && failure != UrlRequestStatus.Success, "Failure completion");
        Require(events.ToArray() is ["redirect", "response", "complete"], "Redirect order: " + string.Join(",", events));
        Require(threads.Count == 1, "Resource callbacks must share the CEF IO thread");
        return new Dictionary<string, object>
        {
            ["results"] = expected, ["redirect"] = redirect.ToString(), ["continue"] = resume.ToString(),
            ["cancel"] = cancel.ToString(), ["failure"] = failure.ToString(), ["ioThreadCount"] = threads.Count
        };
    }

    private static void CheckReadOnly(Action write)
    {
        try { write(); }
        catch (NotSupportedException) { return; }
        throw new InvalidOperationException("Read-only HTTP message accepted a write.");
    }

    private void CheckThread()
    {
        Require(currentThreadIsIo?.Invoke() != false, "Request callback was not on CEF IO");
        threads.TryAdd(Environment.CurrentManagedThreadId, 0);
    }

    private static string Path(IRequest request) => new Uri(request.Url).AbsolutePath;
    private static void Require(bool condition, string message)
    {
        if (!condition) { throw new InvalidOperationException(message); }
    }

    private sealed class ResourceHandler(RequestFixture fixture) : ResourceRequestHandler
    {
        protected override bool OnProtocolExecution(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request)
        {
            fixture.CheckThread();
            fixture.ProtocolBlocked.TrySetResult(request.Url.StartsWith("probe-denied:", StringComparison.Ordinal));
            return false;
        }

        protected override ICookieAccessFilter? GetCookieAccessFilter(IWebBrowser control, IBrowser browser, IFrame frame,
            IRequest request) => Path(request) == "/request-cookie" ? fixture.filter : null;

        protected override CefReturnValue OnBeforeResourceLoad(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IRequestCallback callback)
        {
            fixture.CheckThread();
            Require(!request.IsReadOnly, "Before-load request must be writable");
            switch (Path(request))
            {
                case "/request-delayed":
                    request.SetHeaderByName("X-Fixture", "continued", true);
                    _ = Task.Run(async () => { await Task.Delay(25); using (callback) { callback.Continue(true); } });
                    return CefReturnValue.ContinueAsync;
                case "/request-cancel":
                    return CefReturnValue.Cancel;
                case "/request-original":
                    request.Url = new Uri(new Uri(request.Url), "/request-final").AbsoluteUri;
                    return CefReturnValue.Continue;
                default:
                    return CefReturnValue.Continue;
            }
        }

        protected override void OnResourceRedirect(IWebBrowser browserControl, IBrowser browser, IFrame frame, IRequest request,
            IResponse response, ref string newUrl)
        {
            fixture.CheckThread();
            Require(request.IsReadOnly && response.IsReadOnly, "Redirect response must be read-only");
            if (Path(request) == "/request-redirect" && response.StatusCode == 302 &&
                new Uri(newUrl).AbsolutePath == "/request-original" && request.Identifier == fixture.ids[Path(request)])
                fixture.events.Enqueue("redirect");
            CheckReadOnly(() => response.StatusCode = 200);
            CheckReadOnly(() => response.Headers.Clear());
        }

        protected override bool OnResourceResponse(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IResponse response)
        {
            fixture.CheckThread();
            if (Path(request) == "/request-final" && response.StatusCode == 200 && response.IsReadOnly)
                fixture.events.Enqueue("response");
            return false;
        }

        protected override void OnResourceLoadComplete(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IResponse response, UrlRequestStatus status, long receivedContentLength)
        {
            fixture.CheckThread();
            if (Path(request) == "/request-final" && receivedContentLength == "redirected".Length &&
                request.Identifier == fixture.ids["/request-redirect"]) fixture.events.Enqueue("complete");
            fixture.completed[Path(request)] = status;
        }

        protected override IResponseFilter? GetResourceResponseFilter(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IResponse response) => Path(request) == "/request-filter" ? new UppercaseFilter() :
                Path(request) == "/request-chunks" ? fixture.chunks : null;
    }

    private sealed class UppercaseFilter(bool flush = false) : IResponseFilter
    {
        internal bool Initialized, Flushed;
        internal int Blocks;
        private long consumed;
        public bool InitFilter() => Initialized = true;

        public FilterStatus Filter(Stream? dataIn, out long dataInRead, Stream dataOut, out long dataOutWritten)
        {
            dataInRead = dataOutWritten = 0;
            if (dataIn == null || dataIn.Length == 0)
            {
                // CEF can request a flush between chunks as well as at end of input.
                if (flush && consumed == 3 * 65536 && !Flushed)
                {
                    dataOut.WriteByte((byte)'!');
                    dataOutWritten = 1;
                    Flushed = true;
                }
                return FilterStatus.Done;
            }
            Blocks++;
            long amount = Math.Min(dataIn.Length, dataOut.Length);
            for (long i = 0; i < amount; ++i)
            {
                int value = dataIn.ReadByte();
                dataOut.WriteByte((byte)char.ToUpperInvariant((char)value));
            }
            consumed += amount;
            dataInRead = dataOutWritten = amount;
            return !flush && amount == dataIn.Length ? FilterStatus.Done : FilterStatus.NeedMoreData;
        }

        public void Dispose() { }
    }
}
