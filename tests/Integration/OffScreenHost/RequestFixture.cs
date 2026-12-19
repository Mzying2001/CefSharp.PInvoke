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
            Sent = cookie.Name == "outgoing";
            return false;
        }
        public bool CanSaveCookie(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request, IResponse response, Cookie cookie)
        {
            Saved = cookie.Name == "blocked";
            return false;
        }
    }

    private readonly DenyCookies filter = new();
    private readonly ConcurrentDictionary<string, UrlRequestStatus> completed = new ConcurrentDictionary<string, UrlRequestStatus>();
    private readonly ConcurrentDictionary<int, byte> threads = new ConcurrentDictionary<int, byte>();
    private readonly Func<bool>? currentThreadIsIo = onIo;
    internal ResourceFixture Resources { get; } = new ResourceFixture();

    protected override IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser browserControl, IBrowser browser, IFrame frame,
        IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
    {
        string path = Path(request);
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
        for (int i = 0; i < 100 && completed.Count < 5; ++i) { await Task.Delay(20); }
        Require(completed.TryGetValue("/request-final", out var redirect) && redirect == UrlRequestStatus.Success, "Redirect completion");
        Require(completed.TryGetValue("/request-delayed", out var resume) && resume == UrlRequestStatus.Success, "Continue completion");
        Require(completed.TryGetValue("/request-cancel", out var cancel) && cancel != UrlRequestStatus.Success, "Cancel completion");
        Require(completed.TryGetValue("/request-failure", out var failure) && failure != UrlRequestStatus.Success, "Failure completion");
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
            CheckReadOnly(() => response.StatusCode = 200);
            CheckReadOnly(() => response.Headers.Clear());
        }

        protected override void OnResourceLoadComplete(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IResponse response, UrlRequestStatus status, long receivedContentLength)
        {
            fixture.CheckThread();
            fixture.completed[Path(request)] = status;
        }

        protected override IResponseFilter? GetResourceResponseFilter(IWebBrowser browserControl, IBrowser browser, IFrame frame,
            IRequest request, IResponse response) => Path(request) == "/request-filter" ? new UppercaseFilter() : null;
    }

    private sealed class UppercaseFilter : IResponseFilter
    {
        public bool InitFilter() => true;

        public FilterStatus Filter(Stream? dataIn, out long dataInRead, Stream dataOut, out long dataOutWritten)
        {
            dataInRead = dataOutWritten = 0;
            if (dataIn == null) { return FilterStatus.Done; }
            long amount = Math.Min(dataIn.Length, dataOut.Length);
            for (long i = 0; i < amount; ++i)
            {
                int value = dataIn.ReadByte();
                dataOut.WriteByte((byte)char.ToUpperInvariant((char)value));
            }
            dataInRead = dataOutWritten = amount;
            return amount == dataIn.Length ? FilterStatus.Done : FilterStatus.NeedMoreData;
        }

        public void Dispose() { }
    }
}
