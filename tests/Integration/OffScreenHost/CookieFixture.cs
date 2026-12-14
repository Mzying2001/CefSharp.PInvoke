using CefSharp;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

internal static class CookieFixture
{
    internal const string ReadHeader = "return await (await fetch('/cookie', {cache:'no-store'})).text();";
    private const string Name = "pinvoke_fixture";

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
        public virtual void Dispose() => IsDisposed = true;
    }

    private sealed class SetCallback : Callback, ISetCookieCallback
    {
        internal readonly TaskCompletionSource<bool> Result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnComplete(bool success) => Result.TrySetResult(success);
    }

    private sealed class DeleteCallback : Callback, IDeleteCookiesCallback
    {
        internal readonly TaskCompletionSource<int> Result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnComplete(int count) => Result.TrySetResult(count);
    }

    private sealed class CompletionCallback : Callback, ICompletionCallback
    {
        internal readonly TaskCompletionSource<bool> Result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public void OnComplete() => Result.TrySetResult(true);
    }

    private sealed class Visitor : ICookieVisitor
    {
        private readonly List<string> cookies = new List<string>();
        internal readonly TaskCompletionSource<string[]> Result = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Visit(Cookie cookie, int count, int total, ref bool deleteCookie)
        {
            cookies.Add(cookie.Name + "=" + cookie.Value);
            return true;
        }

        public void Dispose() => Result.TrySetResult(cookies.ToArray());
    }
}
