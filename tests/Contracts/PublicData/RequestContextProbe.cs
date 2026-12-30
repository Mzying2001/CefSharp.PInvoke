#if LIVE_PROTOCOL
using System.Reflection;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.Handler;
using CefSharp.OffScreen;
using CefSharp.Preferences;
using CefSharp.SchemeHandler;

internal static class RequestContextProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);
    private static readonly Type Context = typeof(IRequestContext);
    private static readonly Type Text = typeof(string);
    private static readonly Type Port = typeof(int?);
    private static readonly Type Error = typeof(string).MakeByRefType();
    private static readonly Type Extensions = typeof(RequestContextExtensions);

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings
        {
            RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N"))
        };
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
        object? Call(object target, string name, Type[] signature, params object?[] parameters)
        {
            Type owner = target as Type ?? target.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodBase method = name == ".ctor" ? owner.GetConstructor(signature)! :
                owner.GetMethod(name, flags, null, signature, null) ?? throw new MissingMethodException(owner.FullName, name);
            var result = method is ConstructorInfo ctor ? ctor.Invoke(parameters) :
                method.Invoke(target is Type ? null : target, parameters);
            string assembly = owner.Assembly.GetName().Name!;
            if (assembly == "CefSharp.Core.Runtime")
                records.Add(new { type = owner.FullName, name, parameters = signature.Select(t => t.Name) });
            else
                records.Add(new { type = owner.FullName, method.Name, id = $"{assembly}/0x{method.MetadataToken:x8}" });
            return result;
        }
        void Expect(object? value, object? expected)
        {
            if (!Equals(value, expected)) throw new InvalidDataException($"Expected {expected}, observed {value}");
        }
        void ProxyPreference(object? result, string server)
        {
            if (result is not IDictionary<string, object> value)
                throw new InvalidDataException($"Missing proxy preference for {server}");
            Expect(value["mode"], "fixed_servers");
            Expect(value["server"], server);
        }
        Task<object> ReadProxy(IRequestContext context) =>
            Cef.UIThreadTaskFactory.StartNew(() => context.GetPreference("proxy")).WaitAsync(Timeout);
        async Task<IRequestContext> CreateReady(Action<RequestContextBuilder>? configure = null)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = RequestContext.Configure().OnInitialize(_ => completion.TrySetResult(true));
            configure?.Invoke(builder);
            var created = builder.Create();
            try { await completion.Task.WaitAsync(Timeout); }
            catch { created.Dispose(); throw; }
            return created;
        }
        using var context = await CreateReady();
        ProxyPreference(Call(Extensions, "GetProxyDictionary", [Text, Text, Port], null, "127.0.0.1", null), "http://127.0.0.1");
        foreach (var (types, args, server) in new (Type[], object?[], string)[]
        {
            ([Context, Text, Error], [context, "127.0.0.1", null], "http://127.0.0.1"),
            ([Context, Text, Port, Error], [context, "127.0.0.1", 18881, null], "http://127.0.0.1:18881"),
            ([Context, Text, Text, Port, Error], [context, "socks5", "127.0.0.1", 18882, null], "socks5://127.0.0.1:18882")
        })
        {
            Expect(await Cef.UIThreadTaskFactory.StartNew(() => Call(Extensions, "SetProxy", types, args)).WaitAsync(Timeout), true);
            if (!string.IsNullOrEmpty((string?)args[^1])) throw new InvalidDataException((string?)args[^1]);
            ProxyPreference(await ReadProxy(context), server);
        }
        foreach (var (types, args, server) in new (Type[], object?[], string)[]
        {
            ([Context, Text, Port], [context, "127.0.0.1", 18883], "http://127.0.0.1:18883"),
            ([Context, Text, Text, Port], [context, "socks5", "127.0.0.1", 18884], "socks5://127.0.0.1:18884")
        })
        {
            var set = (Task<SetProxyResponse>)Call(Extensions, "SetProxyAsync", types, args)!;
            var response = await set.WaitAsync(Timeout);
            if (!response.Success || !string.IsNullOrEmpty(response.ErrorMessage))
                throw new InvalidDataException(response.ErrorMessage);
            ProxyPreference(await ReadProxy(context), server);
        }

        foreach (var (types, args, server) in new (Type[], object?[], string)[]
        {
            ([Text], ["127.0.0.1"], "http://127.0.0.1"),
            ([Text, Port], ["127.0.0.1", 18885], "http://127.0.0.1:18885"),
            ([Text, Text, Port], ["socks5", "127.0.0.1", 18886], "socks5://127.0.0.1:18886")
        })
        {
            using var configured = await CreateReady(builder => Expect(Call(builder, "WithProxyServer", types, args), builder));
            ProxyPreference(await ReadProxy(configured), server);
        }
        {
            var handler = new RequestContextHandler();
            var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<IRequestContext> ready = current => initialized.TrySetResult(!current.IsGlobal);
            Expect(Call(handler, "OnInitialize", [typeof(Action<IRequestContext>)], ready), handler);
            Expect(Call(handler, "SetPreferenceOnContextInitialized", [Text, typeof(object)], "intl.accept_languages", "de-DE"), handler);
            Expect(Call(handler, "SetProxyOnContextInitialized", [Text, Port], "127.0.0.1", null), handler);
            Expect(Call(handler, "SetProxyOnContextInitialized", [Text, Text, Port], "socks5", "127.0.0.1", 18887), handler);
            using var configured = new RequestContext(handler);
            Expect(await initialized.Task.WaitAsync(Timeout), true);
            Expect(await Cef.UIThreadTaskFactory.StartNew(() => configured.GetPreference("intl.accept_languages")).WaitAsync(Timeout), "de-DE");
            ProxyPreference(await ReadProxy(configured), "socks5://127.0.0.1:18887");
        }

        using var isolated = await CreateReady();
        var resolved = await ((Task<ResolveCallbackResult>)Call(isolated, "ResolveHostAsync", [typeof(Uri)], new Uri("http://localhost/"))!).WaitAsync(Timeout);
        if (resolved.Result != CefErrorCode.None || !resolved.ResolvedIpAddresses.Any(a => System.Net.IPAddress.TryParse(a, out var ip) && System.Net.IPAddress.IsLoopback(ip)))
            throw new InvalidDataException("Localhost resolution");

        const string url = "http://localhost:31984/context-fixture?value=42";
        var arrival = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<IDictionary<string, object>, Task> app = async env =>
        {
            if (!Equals(env["owin.RequestPath"], "/context-fixture")) return;
            Expect(env["owin.RequestMethod"], "GET");
            Expect(env["owin.RequestQueryString"], "value=42");
            var headers = (IDictionary<string, string[]>)env["owin.ResponseHeaders"];
            headers["Content-Type"] = ["text/html; charset=UTF-8"];
            byte[] page = Encoding.UTF8.GetBytes("<!doctype html><main>request context fixture</main>");
            await ((Stream)env["owin.ResponseBody"]).WriteAsync(page);
            arrival.TrySetResult(true);
        };
        var callbackType = typeof(Func<IDictionary<string, object>, Task>);
        var factoryType = typeof(OwinSchemeHandlerFactory);
        var factory = (ISchemeHandlerFactory)Call(factoryType, ".ctor", [callbackType], app)!;
        using var resource = (IDisposable)Call(factory, "Create", [typeof(IBrowser), typeof(IFrame), Text, typeof(IRequest)], null, null, "http", null)!;
        Expect(resource.GetType(), typeof(OwinResourceHandler));
        Expect(Call(isolated, "RegisterSchemeHandlerFactory", [Text, Text, typeof(ISchemeHandlerFactory)], "http", "localhost", factory), true);
        Call(Extensions, "RegisterOwinSchemeHandlerFactory", [Context, Text, Text, callbackType], isolated, "http", "localhost", app);
        using var view = new ChromiumWebBrowser(url, requestContext: isolated);
        var loaded = await view.WaitForInitialLoadAsync().WaitAsync(Timeout);
        if (!loaded.Success) throw new InvalidDataException($"Scheme navigation: {loaded.ErrorCode}");
        Expect(await arrival.Task.WaitAsync(Timeout), true);
        if (!(await view.GetSourceAsync().WaitAsync(Timeout)).Contains("request context fixture", StringComparison.Ordinal))
            throw new InvalidDataException("Scheme response body");
        // Navigation runs the factory and the handler's asynchronous request implementation.
        var process = typeof(OwinResourceHandler).GetMethod("ProcessRequestAsync", [typeof(IRequest), typeof(ICallback)])!;
        records.Add(new { type = process.DeclaringType!.FullName, process.Name, id = $"CefSharp/0x{process.MetadataToken:x8}" });
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
#endif
