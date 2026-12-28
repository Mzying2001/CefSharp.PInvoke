#if LIVE_PROTOCOL
using CefSharp;
using CefSharp.OffScreen;
using System.Reflection;
using System.Text.Json;

internal static class ExtensionProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    public static void Run(string output)
    {
        try
        {
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
            if (!Cef.Initialize(settings)) throw new InvalidOperationException("Initialization");
            List<object> records;
            try { records = Exercise().GetAwaiter().GetResult(); }
            finally
            {
                try { Cef.WaitForBrowsersToClose(10000); }
                finally { Cef.Shutdown(); }
            }
            File.WriteAllText(output, JsonSerializer.Serialize(records));
        }
        catch (Exception ex)
        {
            File.WriteAllText(output + ".error", ex.ToString());
            Environment.ExitCode = 1;
        }
    }

    private static async Task<List<object>> Exercise()
    {
        const string page = "data:text/html,<title>probe</title><main>fixture</main>";
        using var view = new ChromiumWebBrowser(page);
        await view.WaitForInitialLoadAsync().WaitAsync(Timeout);
        var browser = view.GetBrowser();
        var records = new List<object>();
        object? Invoke(Type owner, string name, string first, params object?[] args)
        {
            var method = owner.GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m =>
                m.Name == name && m.GetParameters().Length == args.Length &&
                m.GetParameters().All(p => args[p.Position] == null || p.ParameterType.IsInstanceOfType(args[p.Position])) &&
                (first == "" || m.GetParameters()[0].ParameterType.Name == first));
            if (method.IsGenericMethodDefinition) method = method.MakeGenericMethod(typeof(int));
            var result = method.Invoke(null, args);
            records.Add(new { type = owner.FullName, method.Name, id = $"{owner.Assembly.GetName().Name}/0x{method.MetadataToken:x8}" });
            return result;
        }
        var web = typeof(WebBrowserExtensions);
        var extra = typeof(WebBrowserExtensionsEx);
        var tools = typeof(DevToolsExtensions);
        var cookies = typeof(AsyncExtensions);
        var context = typeof(RequestContextExtensions);
        const string control = "IChromiumWebBrowserBase";
        async Task<T> Run<T>(Type owner, string name, string first, params object?[] args)
        {
            try { return await ((Task<T>)Invoke(owner, name, first, args)!).WaitAsync(Timeout); }
            catch (Exception ex) { throw new InvalidDataException(name + " " + first, ex); }
        }

        using var frame = (IFrame)Invoke(web, "GetMainFrame", "", view)!;
        using var focused = (IFrame)Invoke(web, "GetFocusedFrame", "", view)!;
        var host = (IBrowserHost)Invoke(web, "GetBrowserHost", "", view)!;
        if (!frame.IsMain || !focused.IsValid || host.IsDisposed) throw new InvalidDataException("Browser access");
        void Script(JavascriptResponse result, object expected)
        {
            if (!result.Success || !Equals(result.Result, expected))
                throw new InvalidDataException($"Script: {result.Result} vs {expected}, {result.Message}");
        }
        async Task Evaluate(string code, int expected)
        {
            if (await Run<int>(extra, "EvaluateScriptAsync", "IFrame", frame, code, Timeout) != expected)
                throw new InvalidDataException(code);
        }

        foreach (var (target, receiver) in new (object, string)[] { (view, control), (browser, "IBrowser") })
        {
            if (!(await Run<string>(web, "GetSourceAsync", receiver, target)).Contains("<main>fixture</main>") ||
                !(await Run<string>(web, "GetTextAsync", receiver, target)).Contains("fixture"))
                throw new InvalidDataException("Source and text");
            if (await Run<int>(extra, "EvaluateScriptAsync", receiver, target, "7 * 6", Timeout) != 42) throw new InvalidDataException("Typed script");
            Script(await Run<JavascriptResponse>(web, "EvaluateScriptAsync", receiver, target, "return 42", Timeout, true), 42);
            Script(await Run<JavascriptResponse>(web, "EvaluateScriptAsPromiseAsync",
                target == view ? "IWebBrowser" : receiver, target, "return await Promise.resolve(42);", Timeout), 42);
            Invoke(web, "ExecuteScriptAsync", receiver, target, "window.counter=1;window.plus=x=>window.counter+=x");
            Invoke(web, "ExecuteScriptAsync", receiver, target, "plus", new object[] { 3 });
            await Evaluate("window.counter", 4);
            Invoke(web, "SetZoomLevel", receiver, target, 0.5);
            var zoom = await Run<double>(web, "GetZoomLevelAsync", receiver, target);
            if (Math.Abs(zoom - 0.5) > 0.001) throw new InvalidDataException("Zoom");
            Invoke(web, "SetZoomLevel", receiver, target, 0d);
            using var client = (CefSharp.DevTools.DevToolsClient)Invoke(tools, "GetDevToolsClient", receiver, target)!;
            if ((await client.DOM.GetDocumentAsync().WaitAsync(Timeout)).Root.NodeId <= 0)
                throw new InvalidDataException("DOM");
        }
        Script(await Run<JavascriptResponse>(web, "EvaluateScriptAsync", control, view, "Math.max", new object[] { 1, 42 }), 42);
        Script(await Run<JavascriptResponse>(web, "EvaluateScriptAsync", control, view, Timeout, "Math.max", new object[] { 42, 3 }), 42);
        Script(await Run<JavascriptResponse>(web, "EvaluateScriptAsPromiseAsync", "IFrame", frame,
            "return await Promise.resolve(42);", Timeout, "CefSharp"), 42);
        Invoke(web, "ExecuteScriptAsyncWhenPageLoaded", control, view, "window.loaded=42", true);
        await Evaluate("window.loaded", 42);
        var found = await Run<WaitForSelectorAsyncResponse>(web, "WaitForSelectorAsync", "IWebBrowser", view, "main", Timeout, false);
        if (!found.Success) throw new InvalidDataException("Selector");

        try
        {
            _ = await (Task<WaitForSelectorAsyncResponse>)Invoke(web, "WaitForSelectorAsync", "IWebBrowser",
                view, "#absent", TimeSpan.FromMilliseconds(300), false)!;
            throw new InvalidDataException("Missing selector completed");
        }
        catch (TimeoutException) { }
        var failure = await Run<JavascriptResponse>(web, "EvaluateScriptAsync", control, view,
            "throw new Error('fixture failure')", Timeout, false);
        if (failure.Success || !failure.Message.Contains("fixture failure")) throw new InvalidDataException("Script exception");
        using var cancel = new CancellationTokenSource();
        var waiting = (Task)Invoke(web, "WaitForNavigationAsync", control, view, Timeout, cancel.Token)!;
        cancel.Cancel();
        if (await Task.WhenAny(waiting, Task.Delay(Timeout)) != waiting || !waiting.IsCanceled)
            throw new InvalidDataException("Navigation cancellation");
        var loaded = await Run<LoadUrlAsyncResponse>(web, "LoadUrlAsync", control, view,
            "data:text/html,<title>again</title><p>loaded</p>");
        if (!loaded.Success) throw new InvalidDataException("Navigation");

        using var requestContext = (IRequestContext)Invoke(web, "GetRequestContext", control, view)!;
        using var manager = (ICookieManager)Invoke(web, "GetCookieManager", control, view, null)!;
        using var other = await Run<ICookieManager>(context, "GetCookieManagerAsync", "", requestContext);
        const string origin = "https://example.invalid/";
        var cookie = new Cookie { Name = "test", Value = "one", Path = "/" };
        if (!await Run<bool>(cookies, "SetCookieAsync", "", manager, origin, cookie) ||
            !(await Run<List<Cookie>>(cookies, "VisitAllCookiesAsync", "", other)).Any(c => c.Name == "test") ||
            (await Run<List<Cookie>>(cookies, "VisitUrlCookiesAsync", "", manager, origin, true)).Single().Value != "one" ||
            !await Run<bool>(cookies, "FlushStoreAsync", "", manager) ||
            await Run<int>(cookies, "DeleteCookiesAsync", "", manager, origin, "test") != 1)
            throw new InvalidDataException("Cookies");
        if (!await Run<bool>(context, "ClearHttpAuthCredentialsAsync", "", requestContext)) throw new InvalidDataException("Auth");
        var preference = await Run<CefSharp.Preferences.SetPreferenceResponse>(context, "SetPreferenceAsync", "",
            requestContext, "intl.accept_languages", "fr-CA");
        if (!preference.Success || !Equals(await Cef.UIThreadTaskFactory.StartNew(() =>
            requestContext.GetPreference("intl.accept_languages")), "fr-CA")) throw new InvalidDataException("Preference");
        return records;
    }
}
#endif
