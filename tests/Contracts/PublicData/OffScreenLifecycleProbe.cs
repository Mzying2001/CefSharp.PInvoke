#if LIVE_PROTOCOL
using System.Reflection;
using System.Text.Json;
using CefSharp;
using CefSharp.Event;
using CefSharp.Handler;
using CefSharp.Internals;
using CefSharp.OffScreen;
using CefSharp.Web;

internal static class OffScreenLifecycleProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private sealed class PopupHandler : LifeSpanHandler
    {
        public Func<IPopupFeatures, bool> Check { get; set; } = null!;
        public TaskCompletionSource<bool> Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override bool OnBeforePopup(IWebBrowser control, IBrowser browser, IFrame frame,
            string targetUrl, string targetFrameName, WindowOpenDisposition disposition, bool userGesture,
            IPopupFeatures features, IWindowInfo window, IBrowserSettings settings, ref bool noJavascriptAccess,
            out IWebBrowser newBrowser)
        {
            newBrowser = null!;
            try { Seen.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) && targetFrameName == "fixture" && Check(features)); }
            catch (Exception e) { Seen.TrySetException(e); }
            return true;
        }
    }

    public sealed class Addition
    {
        public int Add(int value) => value + 1;
    }

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings
        {
            RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N"))
        };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        settings.CefCommandLineArgs["disable-popup-blocking"] = "";
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("Initialization");
        try { Exercise(output).GetAwaiter().GetResult(); }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
    }

    private static async Task Exercise(string output)
    {
        var records = new List<object>();
        void Record(MethodBase method)
        {
            var owner = method.DeclaringType!;
            string assembly = owner.Assembly.GetName().Name!;
            if (assembly == "CefSharp.Core.Runtime")
                records.Add(new { type = owner.FullName, name = method.Name, parameters = method.GetParameters().Select(p => p.ParameterType.Name) });
            else
                records.Add(new { type = owner.FullName, method.Name, id = $"{assembly}/0x{method.MetadataToken:x8}" });
        }
        object? Call(object target, string name, Type[] signature, params object?[] values)
        {
            Type type = target as Type ?? target.GetType();
            var method = type.GetMethod(name, Members, null, signature, null) ?? throw new MissingMethodException(type.FullName, name);
            var result = method.Invoke(target is Type ? null : target, values);
            Record(method);
            return result;
        }
        void Expect(object? actual, object? expected)
        {
            if (!Equals(actual, expected)) throw new InvalidDataException($"Expected {expected}, observed {actual}");
        }

        var initialized = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offScreen = typeof(ChromiumWebBrowser);
        var adapterField = offScreen.GetField("managedCefBrowserAdapter", Members)!;
        using (var html = new ChromiumWebBrowser((HtmlString)"<title>HtmlString fixture</title><main>offscreen HTML</main>",
            onAfterBrowserCreated: created => initialized.TrySetResult(created.Identifier)))
        {
            Expect((await html.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success, true);
            Expect(await initialized.Task.WaitAsync(Timeout), html.GetBrowser().Identifier);
            var expected = await html.EvaluateScriptAsync("document.title + ':' + document.querySelector('main').textContent").WaitAsync(Timeout);
            Expect(expected.Success, true);
            Expect(expected.Result, "HtmlString fixture:offscreen HTML");
            Record(offScreen.GetConstructor([typeof(HtmlString), typeof(IBrowserSettings), typeof(IRequestContext),
                typeof(bool), typeof(Action<IBrowser>), typeof(bool)])!);
            ((IWebBrowserInternal)html).SetTooltipText("offscreen tooltip");
            Expect(Call(html, "get_TooltipText", []), "offscreen tooltip");
            ((IWebBrowserInternal)html).SetTooltipText(string.Empty);
            Expect(html.TooltipText, string.Empty);
            var htmlAdapter = (IBrowserAdapter)adapterField.GetValue(html)!;
            Call(html, "Dispose", []);
            html.Dispose();
            Expect(html.IsDisposed && !html.IsBrowserInitialized && htmlAdapter.IsDisposed, true);
            Record(offScreen.GetMethod("Dispose", Members, null, [typeof(bool)], null)!);
        }
        using var context = new RequestContext();
        const string page = "data:text/html,<title>Lifecycle</title><body style='background:red'>fixture</body>";
        using var view = new ChromiumWebBrowser(page, requestContext: context, automaticallyCreateBrowser: false);
        Expect(Call(view, "get_RequestContext", []), context);
        var popup = new PopupHandler
        {
            Check = features =>
            {
                Expect(Call(features, "get_IsPopup", []), true);
                Expect(Call(features, "get_Width", []), 420);
                Expect(Call(features, "get_Height", []), 320);
                Expect(Call(features, "get_X", []), 40);
                Expect(Call(features, "get_Y", []), 50);
                // The callback owns the original. The official wrapper only borrows the
                // feature pointer, so inspect and collect both copies before returning.
                var clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Record(RuntimeCleanupProbe.VerifyFinalizer(features.GetType(), () =>
                {
                    var copy = (IPopupFeatures)clone.Invoke(features, null)!;
                    Expect(copy.IsPopup, true);
                    Expect(copy.Width, 420);
                    return copy;
                }));
                Call(features, "Dispose", [typeof(bool)], true);
                Call(features, "Dispose", []);
                return true;
            }
        };
        view.LifeSpanHandler = popup;
        using var idleView = new ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
        var adapter = (IBrowserAdapter)adapterField.GetValue(view)!;
        Expect(Call(adapter, "get_IsDisposed", []), false);
        var adapterType = adapter.GetType();
        Record(adapterType.GetConstructor([typeof(IWebBrowserInternal), typeof(bool)])!);
        Expect(Call(adapter, "get_JavascriptObjectRepository", []), view.JavascriptObjectRepository);
        if (Call(adapter, "get_JavascriptCallbackFactory", []) is not IJavascriptCallbackFactory ||
            Call(adapter, "get_MethodRunnerQueue", []) is not IMethodRunnerQueue)
            throw new InvalidDataException("Adapter bindings");
        using (var idleAdapter = (IBrowserAdapter)Call(typeof(CefSharp.ManagedCefBrowserAdapter), "Create",
            [typeof(IWebBrowserInternal), typeof(bool)], idleView, true)!)
        {
            Expect(idleAdapter.GetType(), adapterType);
            Expect(Call(idleAdapter, "GetBrowser", [typeof(int)], -1), null);
            Call(idleAdapter, "Dispose", []);
            Expect(Call(idleAdapter, "get_IsDisposed", []), true);
        }

        var painted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        view.Paint += (_, args) => { if (!args.IsPopup && args.Width > 0 && args.Height > 0) painted.TrySetResult(true); };
        using var info = new WindowInfo();
        info.SetAsWindowless(IntPtr.Zero);
        using var browserSettings = new BrowserSettings(false);
        var started = (Task<IBrowser>)Call(view, "CreateBrowserAsync", [typeof(IWindowInfo), typeof(IBrowserSettings)], info, browserSettings)!;
        var browser = await started.WaitAsync(Timeout);
        Expect(browser.Identifier, view.GetBrowser().Identifier);
        Expect(await painted.Task.WaitAsync(Timeout), true);
        Expect((await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success, true);
        Expect(((IBrowser)Call(adapter, "GetBrowser", [typeof(int)], browser.Identifier)!).Identifier, browser.Identifier);
        Record(adapterType.GetMethod("CreateBrowser", [typeof(IWindowInfo), typeof(IBrowserSettings), typeof(IRequestContext), typeof(string)])!);
        Record(adapterType.GetMethod("OnAfterBrowserCreated", [typeof(IBrowser)])!);
        await ((Task)Call(view, "WaitForRenderIdleAsync", [typeof(int), typeof(TimeSpan?), typeof(CancellationToken)], 50, Timeout, CancellationToken.None)!).WaitAsync(Timeout);

        var repository = view.JavascriptObjectRepository;
        var resolved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var boundOne = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var boundMany = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int resolveCalls = 0, oneCalls = 0, manyCalls = 0;
        EventHandler<JavascriptBindingEventArgs> resolve = (_, args) =>
        {
            Interlocked.Increment(ref resolveCalls);
            if (args.ObjectName != "fixture") return;
            args.ObjectRepository.Register("fixture", new Addition());
            resolved.TrySetResult(true);
        };
        EventHandler<JavascriptBindingCompleteEventArgs> one = (_, args) =>
        {
            Interlocked.Increment(ref oneCalls);
            boundOne.TrySetResult(args.ObjectName == "fixture");
        };
        EventHandler<JavascriptBindingMultipleCompleteEventArgs> many = (_, args) =>
        {
            Interlocked.Increment(ref manyCalls);
            boundMany.TrySetResult(args.ObjectNames.SequenceEqual(["fixture"]));
        };
        Call(repository, "add_ResolveObject", [resolve.GetType()], resolve);
        Call(repository, "add_ObjectBoundInJavascript", [one.GetType()], one);
        Call(repository, "add_ObjectsBoundInJavascript", [many.GetType()], many);
        var bound = (Task<IList<string>>)Call(typeof(JavascriptBindingExtensions), "EnsureObjectBoundAsync",
            [typeof(IWebBrowser), typeof(string[])], view, new[] { "fixture" })!;
        if (!(await bound.WaitAsync(Timeout)).SequenceEqual(["fixture"])) throw new InvalidDataException("Bound objects");
        Expect(await resolved.Task.WaitAsync(Timeout), true);
        Expect(await boundOne.Task.WaitAsync(Timeout), true);
        Expect(await boundMany.Task.WaitAsync(Timeout), true);
        var reply = await view.EvaluateScriptAsPromiseAsync("return await fixture.add(41);").WaitAsync(Timeout);
        if (!reply.Success || !Equals(reply.Result, 42)) throw new InvalidDataException(reply.Message);
        Call(repository, "remove_ResolveObject", [resolve.GetType()], resolve);
        Call(repository, "remove_ObjectBoundInJavascript", [one.GetType()], one);
        Call(repository, "remove_ObjectsBoundInJavascript", [many.GetType()], many);
        int lastResolve = Volatile.Read(ref resolveCalls);
        Expect(((IJavascriptObjectRepositoryInternal)repository).GetObjects(page, ["unregistered"]).Count, 0);
        Expect(Volatile.Read(ref resolveCalls), lastResolve);
        if (!(await view.EnsureObjectBoundAsync("fixture").WaitAsync(Timeout)).SequenceEqual(["fixture"]))
            throw new InvalidDataException("Cached binding");
        Expect(Volatile.Read(ref oneCalls), 1);
        Expect(Volatile.Read(ref manyCalls), 1);

        var open = await view.EvaluateScriptAsync("window.open('about:blank', 'fixture', 'popup,left=40,top=50,width=420,height=320'); true;").WaitAsync(Timeout);
        Expect(open.Result, true);
        Expect(await popup.Seen.Task.WaitAsync(Timeout), true);
        view.Dispose();
        Expect(Call(adapter, "get_IsDisposed", []), true);
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
#endif
