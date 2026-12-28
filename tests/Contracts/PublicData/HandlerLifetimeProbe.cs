#if LIVE_PROTOCOL
using System.Collections.Specialized;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.Handler;
using CefSharp.Internals;
using CefSharp.OffScreen;

internal static class HandlerLifetimeProbe
{
    private const string Origin = "http://127.0.0.1:1";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private sealed class Resource : ResourceRequestHandler
    {
        internal TaskCompletionSource<bool> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override IResourceHandler GetResourceHandler(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request) =>
            ResourceHandler.FromString("resource fixture", mimeType: "text/plain");

        protected override void Dispose()
        {
            base.Dispose();
            Released.TrySetResult(true);
        }
    }

    private sealed class Factory : IResourceRequestHandlerFactory
    {
        internal Resource Resource { get; } = new();
        internal InMemoryResourceRequestHandler Memory { get; } =
            new(Encoding.UTF8.GetBytes("<title>memory fixture</title>"), "text/html");
        public bool HasHandlers => true;

        public IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser chromiumWebBrowser, IBrowser browser,
            IFrame frame, IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
        {
            disableDefaultHandling = true;
            return request.Url switch
            {
                Origin + "/memory" => Memory,
                Origin + "/resource" => Resource,
                _ => null
            };
        }
    }

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initializer = new InitializeAsyncBrowserProcessHandler(signal);
        var records = new List<object>();
        Require(Cef.Initialize(settings, false, initializer), "Initialization");
        try
        {
            Require(signal.Task.WaitAsync(Timeout).GetAwaiter().GetResult(), "Context initialization delivery");
            Observe(initializer, records).GetAwaiter().GetResult();
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
        Require(initializer.IsDisposed, "Browser process handler release at shutdown");
        Record(records, typeof(BrowserProcessHandler).GetProperty("IsDisposed")!.GetMethod!);
        Record(records, typeof(BrowserProcessHandler).GetMethod("Dispose", Methods)!);
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }

    private static async Task Observe(InitializeAsyncBrowserProcessHandler initializer, List<object> records)
    {
        Require(!initializer.IsDisposed, "Live browser process handler");
        var initialization = typeof(InitializeAsyncBrowserProcessHandler);
        Record(records, initialization.GetConstructor([typeof(TaskCompletionSource<bool>)])!);
        Record(records, initialization.GetMethod("OnContextInitialized", Methods)!);

        var factory = new Factory();
        using var view = new ChromiumWebBrowser(Origin + "/memory", automaticallyCreateBrowser: false);
        view.ResourceRequestHandlerFactory = factory;
        view.FocusHandler = new NoFocusHandler();
        view.CreateBrowser();
        Require((await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success, "In-memory navigation");
        var title = await view.EvaluateScriptAsync("document.title").WaitAsync(Timeout);
        Require(title.Success && Equals(title.Result, "memory fixture"), "In-memory resource body");
        factory.Memory.Dispose();
        Record(records, typeof(InMemoryResourceRequestHandler).GetConstructor([typeof(byte[]), typeof(string)])!);
        Record(records, typeof(InMemoryResourceRequestHandler).GetMethod("Dispose", Methods)!);
        Require(view.FocusHandler.OnSetFocus(view, view.GetBrowser(), CefFocusSource.FocusSourceNavigation), "NoFocusHandler navigation");
        Record(records, typeof(NoFocusHandler).GetConstructor(Type.EmptyTypes)!);
        var response = await view.EvaluateScriptAsPromiseAsync("return await (await fetch('/resource')).text();").WaitAsync(Timeout);
        Require(response.Success && Equals(response.Result, "resource fixture"), "Resource request body");
        Require(await factory.Resource.Released.Task.WaitAsync(Timeout), "Resource request disposal");
        Record(records, typeof(ResourceRequestHandler).GetMethod("Dispose", Methods)!);

        var audio = new AudioHandler();
        Require(!audio.IsDisposed, "Live audio handler");
        audio.Dispose();
        Require(audio.IsDisposed, "Disposed audio handler");
        audio.Dispose();
        Record(records, typeof(AudioHandler).GetProperty("IsDisposed")!.GetMethod!);
        Record(records, typeof(AudioHandler).GetMethod("Dispose", Methods, null, Type.EmptyTypes, null)!);
        Record(records, typeof(AudioHandler).GetMethod("Dispose", Methods, null, [typeof(bool)], null)!);

        using var request = new Request();
        using var post = new PostData();
        request.Headers = new NameValueCollection { ["Content-Type"] = "text/plain; charset=utf-16" };
        PostDataExtensions.AddData(post, "characters", Encoding.Unicode);
        Require(PostDataExtensions.GetBody(post.Elements.Single(), PostDataExtensions.GetCharSet(request)) == "characters", "Post data encoding");
        Record(records, typeof(PostDataExtensions).GetMethod("GetCharSet")!);

        var blocked = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wins = TaskTimeoutExtensions.WaitAsync(Task.FromResult(42), Timeout);
        Require(await wins == 42, "Completed timeout helper task");
        try
        {
            await TaskTimeoutExtensions.WaitAsync(blocked.Task, TimeSpan.Zero);
            throw new InvalidDataException("Timeout helper accepted an incomplete task");
        }
        catch (TimeoutException) { }
        Require(!blocked.Task.IsCompleted, "Timeout helper left the input task active");
        Record(records, typeof(TaskTimeoutExtensions).GetMethods(Methods).Single(method =>
            method.Name == "WaitAsync" && method.GetParameters() is [_, { ParameterType: var timeout }] && timeout == typeof(TimeSpan)));
    }

    private static void Record(List<object> records, MethodBase method) =>
        records.Add(new { type = method.DeclaringType!.FullName, method.Name, id = $"CefSharp/0x{method.MetadataToken:x8}" });

    private static void Require(bool valid, string stage)
    {
        if (!valid) throw new InvalidDataException(stage);
    }
}
#endif
