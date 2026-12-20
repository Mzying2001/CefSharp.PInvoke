#nullable enable annotations
using CefSharp;
using CefSharp.Enums;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

internal static class CookieFixture
{
    internal const string ReadHeader = "return await (await fetch('/cookie', {cache:'no-store'})).text();";
    private const string Name = "pinvoke_fixture";

    internal static async Task VerifyManagerAsync(IRequestContext context, List<string> results)
    {
        const string url = "https://cookie.invalid/";
        var initialized = new CompletionCallback();
        using var manager = context.GetCookieManager(initialized);
        Require(await Await(initialized.Result.Task) && !manager.IsDisposed, "Cookie manager initialization");
        var write = await WriteAsync(manager, url, new Cookie { Name = Name, Value = "only", Path = "/", HttpOnly = true });
        var all = new Visitor();
        Require(manager.VisitAllCookies(all) && await Await(all.Result.Task) is [Name + "=only"], "Cookie enumeration");
        var hidden = new Visitor();
        Require(manager.VisitUrlCookies(url, false, hidden) && await Await(hidden.Result.Task) is [], "HttpOnly filtering");
        var flush = new CompletionCallback();
        Require(manager.FlushStore(flush) && await Await(flush.Result.Task), "Cookie flush completion");
        var delete = new DeleteCallback();
        Require(manager.DeleteCookies(url, Name, delete) && await Await(delete.Result.Task) == 1, "Cookie removal");
        var remaining = new Visitor();
        Require(manager.VisitAllCookies(remaining) && await Await(remaining.Result.Task) is [], "Cookie remained after removal");
        foreach (var callback in new Callback[] { initialized, write, flush, delete })
        {
            Require(await Await(callback.Released.Task) && callback.IsDisposed,
                "Release after completion: " + callback.GetType().Name);
        }
        results.Add("cookies.callbacks");
        await VerifyAttributesAsync(manager);
        results.Add("cookies.manager");
        manager.Dispose();
        Require(manager.IsDisposed, "Cookie manager disposal");
        results.Add("cookies.dispose");
    }

    internal static async Task SeedAsync(string url, IRequestContext context, string value)
    {
        using var manager = await context.GetCookieManagerAsync();
        var callback = new SetCallback();
        Require(manager.SetCookie(url, new Cookie { Name = Name, Value = value, HttpOnly = true, Path = "/" }, callback),
            "Cookie set was rejected");
        Require(await Await(callback.Result.Task), "Cookie was not accepted");
    }

    internal static async Task<Dictionary<string, object>> VerifyAsync(string url, IRequestContext first, IRequestContext second,
        IRequestContext shared, Func<Task<JavascriptResponse>> readFirst, Func<Task<JavascriptResponse>> readSecond)
    {
        bool sharedIdentity = first.IsSame(shared);
        Require(first.IsSharingWith(shared), "Explicitly shared request contexts did not share storage");
        Require(!first.IsSharingWith(second), "Independent request contexts shared storage");
        using var manager = await shared.GetCookieManagerAsync();
        var visible = new Visitor();
        Require(manager.VisitUrlCookies(url, true, visible), "Shared cookie visit was rejected");
        string[] cookies = await Await(visible.Result.Task);
        Require(cookies.Length == 1 && cookies[0] == Name + "=first", "Shared context did not visit the first cookie");
        var hidden = new Visitor();
        Require(manager.VisitUrlCookies(url, false, hidden), "HttpOnly exclusion visit was rejected");
        Require((await Await(hidden.Result.Task)).Length == 0, "HttpOnly cookie was visible");
        await VerifyContextRequestAsync(url, shared, Name + "=first");
        await VerifyContextRequestAsync(url, second, Name + "=second");
        var firstHeader = await readFirst();
        var secondHeader = await readSecond();
        Require(firstHeader.Success && firstHeader.Result as string == Name + "=first", "First browser cookie");
        Require(secondHeader.Success && secondHeader.Result as string == Name + "=second", "Second browser cookie");
        var flushed = new CompletionCallback();
        Require(manager.FlushStore(flushed), "Cookie flush was rejected");
        await Await(flushed.Result.Task);
        var deleted = new DeleteCallback();
        Require(manager.DeleteCookies(url, Name, deleted), "Cookie delete was rejected");
        Require(await Await(deleted.Result.Task) == 1, "Shared cookie deletion count");
        await VerifyAttributesAsync(manager);
        var all = new Visitor();
        Require(manager.VisitAllCookies(all), "All-cookie visit was rejected");
        Require((await Await(all.Result.Task)).Length == 0, "Cookie remained after deletion");
        var emptyHeader = await readFirst();
        var retainedHeader = await readSecond();
        Require(emptyHeader.Success && emptyHeader.Result as string == string.Empty, "Deleted cookie reached HTTP server");
        Require(retainedHeader.Success && retainedHeader.Result as string == Name + "=second", "Deletion affected isolated context");
        return new Dictionary<string, object>
        {
            ["first"] = firstHeader.Result, ["second"] = secondHeader.Result, ["shared"] = cookies[0],
            ["deleted"] = emptyHeader.Result, ["isolated"] = retainedHeader.Result, ["sharedIdentity"] = sharedIdentity
        };
    }

    private sealed class CookieClient : IUrlRequestClient
    {
        private readonly System.IO.MemoryStream body = new();
        internal readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool GetAuthCredentials(bool proxy, string host, int port, string realm, string scheme, IAuthCallback callback) => false;
        public void OnDownloadData(IUrlRequest request, System.IO.Stream data) => data.CopyTo(body);
        public void OnDownloadProgress(IUrlRequest request, long current, long total) { }
        public void OnUploadProgress(IUrlRequest request, long current, long total) { }
        public void OnRequestComplete(IUrlRequest request)
        {
            Done.TrySetResult(request.RequestStatus == UrlRequestStatus.Success ?
                System.Text.Encoding.UTF8.GetString(body.ToArray()) : request.RequestStatus.ToString());
            body.Dispose();
        }
    }

    private static async Task VerifyContextRequestAsync(string url, IRequestContext context, string expected)
    {
        using var request = new Request { Url = new Uri(new Uri(url), "/cookie").AbsoluteUri, Method = "GET",
            Flags = UrlRequestFlags.AllowStoredCredentials | UrlRequestFlags.SkipCache };
        var client = new CookieClient();
        using var operation = await Cef.UIThreadTaskFactory.StartNew(() => new UrlRequest(request, client, context));
        var result = await Await(client.Done.Task);
        Require(result == expected, "URL request context: " + result);
    }

    private static async Task VerifyAttributesAsync(ICookieManager manager)
    {
        const string secure = "https://cookie.invalid/scoped/page";
        var cookie = new Cookie
        {
            Name = "scoped", Value = "token", Path = "/scoped", HttpOnly = true,
            Secure = true, SameSite = CookieSameSite.StrictMode, Expires = DateTime.UtcNow.AddDays(1)
        };
        await WriteAsync(manager, secure, cookie);
        foreach (var url in new[] { "https://cookie.invalid/other", "http://cookie.invalid/scoped/page" })
        {
            var hidden = new Visitor();
            Require(manager.VisitUrlCookies(url, true, hidden) && (await Await(hidden.Result.Task)).Length == 0, "Cookie scope");
        }
        var remove = new Visitor(true);
        Require(manager.VisitUrlCookies(secure, true, remove) && (await Await(remove.Result.Task)).Length == 1 &&
            remove.Last is { Secure: true, HttpOnly: true, SameSite: CookieSameSite.StrictMode, Path: "/scoped" } &&
            remove.Last.Expires > DateTime.UtcNow, "Cookie attributes");
        var cleared = new Visitor();
        Require(manager.VisitUrlCookies(secure, true, cleared) && (await Await(cleared.Result.Task)).Length == 0, "Visitor deletion");
        cookie.Expires = DateTime.UtcNow.AddDays(-1);
        await WriteAsync(manager, secure, cookie);
    }

    private static async Task<SetCallback> WriteAsync(ICookieManager manager, string url, Cookie cookie)
    {
        var callback = new SetCallback();
        Require(manager.SetCookie(url, cookie, callback) && await Await(callback.Result.Task), "Set " + cookie.Name);
        return callback;
    }

    internal static async Task VerifyRestartAsync(string cachePath, bool write)
    {
        const string url = "https://restart.invalid/";
        using var context = new RequestContext(new RequestContextSettings { CachePath = cachePath });
        using var manager = await context.GetCookieManagerAsync();
        if (write)
        {
            await WriteAsync(manager, url, new Cookie { Name = "persistent", Value = "yes", Path = "/", Expires = DateTime.UtcNow.AddDays(1) });
            await WriteAsync(manager, url, new Cookie { Name = "session", Value = "temporary", Path = "/" });
            var flush = new CompletionCallback();
            Require(manager.FlushStore(flush) && await Await(flush.Result.Task), "Persistent cookie flush");
        }
        else
        {
            var visitor = new Visitor();
            Require(manager.VisitUrlCookies(url, true, visitor), "Restart visit");
            Require(await Await(visitor.Result.Task) is ["persistent=yes"], "Cookie persistence after restart");
        }
    }

    private static async Task<T> Await<T>(Task<T> task)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))) != task)
        {
            throw new TimeoutException("Cookie callback did not complete.");
        }
        return await task;
    }

    private static void Require(bool result, string operation)
    {
        if (!result) { throw new InvalidOperationException(operation); }
    }

    private abstract class Callback : IDisposable
    {
        public bool IsDisposed { get; private set; }
        internal readonly TaskCompletionSource<bool> Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected abstract bool Completed { get; }

        public void Dispose()
        {
            IsDisposed = true;
            Released.TrySetResult(Completed);
        }
    }

    private sealed class SetCallback : Callback, ISetCookieCallback
    {
        internal readonly TaskCompletionSource<bool> Result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool Completed => Result.Task.IsCompletedSuccessfully;
        public void OnComplete(bool success) => Result.TrySetResult(success);
    }

    private sealed class DeleteCallback : Callback, IDeleteCookiesCallback
    {
        internal readonly TaskCompletionSource<int> Result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool Completed => Result.Task.IsCompletedSuccessfully;
        public void OnComplete(int count) => Result.TrySetResult(count);
    }

    private sealed class CompletionCallback : Callback, ICompletionCallback
    {
        internal readonly TaskCompletionSource<bool> Result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool Completed => Result.Task.IsCompletedSuccessfully;
        public void OnComplete() => Result.TrySetResult(true);
    }

    private sealed class Visitor(bool remove = false) : ICookieVisitor
    {
        internal Cookie? Last;
        private readonly List<string> cookies = new List<string>();
        internal readonly TaskCompletionSource<string[]> Result = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Visit(Cookie cookie, int count, int total, ref bool deleteCookie)
        {
            Last = cookie;
            deleteCookie = remove;
            cookies.Add(cookie.Name + "=" + cookie.Value);
            return true;
        }

        public void Dispose() => Result.TrySetResult(cookies.ToArray());
    }
}
