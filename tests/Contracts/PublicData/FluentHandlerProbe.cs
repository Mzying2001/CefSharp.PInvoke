using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;

public class FluentHandlerProbe : DispatchProxy
{
    private readonly List<(string Method, object?[] Args)> calls = new();

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        calls.Add((method!.Name, args ?? []));
        return method.ReturnType.IsValueType && method.ReturnType != typeof(void)
            ? Activator.CreateInstance(method.ReturnType) : null;
    }

    public static void Run(string output)
    {
        var core = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.Core.dll"));
        var common = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.dll"));
        var records = new List<object>();
        Type From(string name) => core.GetType("CefSharp." + name) ?? common.GetType("CefSharp." + name, true)!;
        void Record(MethodBase method) => records.Add(new
        {
            type = method.DeclaringType!.FullName, method.Name,
            id = $"{method.Module.Assembly.GetName().Name}/0x{method.MetadataToken:x8}"
        });
        object? InvokeMember(MethodBase method, object? target, params object?[] args)
        {
            try
            {
                var result = method is ConstructorInfo c ? c.Invoke(args) : method.Invoke(target, args);
                Record(method);
                return result;
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                throw;
            }
        }
        object? Call(object target, string name, params object?[] args)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            var type = target as Type ?? target.GetType();
            var method = name == ".ctor" ? (MethodBase)type.GetConstructors(flags).Single() : type.GetMethod(name, flags)!;
            return InvokeMember(method, target is Type ? null : target, args);
        }
        FluentHandlerProbe Proxy(string name) => (FluentHandlerProbe)Create(From(name), typeof(FluentHandlerProbe));

        var cases = new Dictionary<string, object?[]>
        {
            ["CanDownload"] = [null, null, "https://fixture.invalid/item", "GET"],
            ["OnBeforeDownload"] = [null, null, Activator.CreateInstance(From("DownloadItem")), Proxy("IBeforeDownloadCallback")],
            ["OnDownloadUpdated"] = [null, null, Activator.CreateInstance(From("DownloadItem")), Proxy("IDownloadItemCallback")],
            ["GetAuthCredentials"] = [true, "fixture.invalid", 42, "realm", "basic", Proxy("IAuthCallback")],
            ["OnDownloadData"] = [Proxy("IUrlRequest"), new MemoryStream([1, 3, 7])],
            ["OnDownloadProgress"] = [Proxy("IUrlRequest"), 5L, 10L],
            ["OnRequestComplete"] = [Proxy("IUrlRequest")],
            ["OnUploadProgress"] = [Proxy("IUrlRequest"), 2L, 9L]
        };
        using var stream = (IDisposable)cases["OnDownloadData"][1]!;
        Delegate Listener(Type signature, Func<object?[], object?> observe)
        {
            var invoke = signature.GetMethod("Invoke")!;
            var args = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            Expression body = Expression.Invoke(Expression.Constant(observe),
                Expression.NewArrayInit(typeof(object), args.Select(a => Expression.Convert(a, typeof(object)))));
            body = invoke.ReturnType == typeof(void) ? Expression.Block(body, Expression.Empty()) : Expression.Convert(body, invoke.ReturnType);
            return Expression.Lambda(signature, body, args).Compile();
        }
        foreach (var (name, callbacks) in new[]
        {
            ("DownloadHandler", new[] { "CanDownload", "OnBeforeDownload", "OnDownloadUpdated" }),
            ("UrlRequestClient", new[] { "GetAuthCredentials", "OnDownloadData", "OnDownloadProgress", "OnRequestComplete", "OnUploadProgress" })
        })
        {
            var clientType = From("Fluent." + name);
            var fromCreate = Call(clientType, "Create")!;
            var builder = Call(From("Fluent." + name + "Builder"), ".ctor")!;
            if (builder.GetType() != fromCreate.GetType()) throw new InvalidDataException(name);
            var hits = new Dictionary<string, int>();
            foreach (var callback in callbacks)
            {
                var method = builder.GetType().GetMethod(callback)!;
                var signature = method.GetParameters()[0].ParameterType;
                var expected = cases[callback];
                var listener = Listener(signature, args =>
                {
                    if (!args.SequenceEqual(expected)) throw new InvalidDataException(callback);
                    hits[callback] = hits.GetValueOrDefault(callback) + 1;
                    return true;
                });
                if (!ReferenceEquals(InvokeMember(method, builder, listener), builder))
                    throw new InvalidDataException(callback + " builder");
            }
            var client = Call(builder, "Build")!;
            foreach (var callback in callbacks)
            {
                var value = Call(client, callback, cases[callback]);
                if (hits.GetValueOrDefault(callback) != 1 || value is bool accepted && !accepted)
                    throw new InvalidDataException(callback);
            }
        }
        var download = From("Fluent.DownloadHandler");
        var item = cases["OnBeforeDownload"][2]!;
        item.GetType().GetProperty("SuggestedFileName")!.SetValue(item, "fixture.txt");
        string folder = Path.GetDirectoryName(output)!;
        foreach (var (mode, args, show) in new (string, object?[], bool)[]
        {
            ("UseFolder", [folder, null], false), ("AskUser", [null], true)
        })
        {
            var handler = Call(download, mode, args)!;
            var callback = Proxy("IBeforeDownloadCallback");
            if (Call(handler, "OnBeforeDownload", null, null, item, callback) is not true)
                throw new InvalidDataException(mode);
            var continuation = callback.calls.Single(c => c.Method == "Continue");
            if (!Equals(continuation.Args[1], show) || (!show && !Equals(continuation.Args[0], Path.Combine(folder, "fixture.txt"))))
                throw new InvalidDataException(mode);
        }

        var defaultClient = Call(From("UrlRequestClient"), ".ctor")!;
        foreach (var name in new[] { "GetAuthCredentials", "OnDownloadData", "OnDownloadProgress", "OnRequestComplete", "OnUploadProgress" })
            if (Call(defaultClient, name, cases[name]) is true) throw new InvalidDataException(name);
        var filter = Call(From("Handler.CookieAccessFilter"), ".ctor")!;
        var cookie = Activator.CreateInstance(From("Cookie"));
        foreach (var (name, args) in new (string, object?[])[]
        {
            ("CanSendCookie", [null, null, null, null, cookie]), ("CanSaveCookie", [null, null, null, null, null, cookie])
        })
            if (Call(filter, name, args) is not false) throw new InvalidDataException(name);
        using var destination = new MemoryStream();
        var responseFilter = (IDisposable)Call(From("ResponseFilter.StreamResponseFilter"), ".ctor", destination)!;
        var response = From("IResponseFilter");
        if (response.GetMethod("InitFilter")!.Invoke(responseFilter, null) is not true)
            throw new InvalidDataException("Stream filter");
        byte[] input = [0, 127, 255];
        using var source = new MemoryStream(input);
        using var sink = new MemoryStream(new byte[input.Length], true);
        object?[] filterArgs = [source, 0L, sink, 0L];
        var status = response.GetMethod("Filter")!.Invoke(responseFilter, filterArgs);
        if (!Equals(filterArgs[1], 3L) || !Equals(filterArgs[3], 3L) ||
            status?.ToString() is not ("Done" or "NeedMoreData") ||
            !destination.ToArray().SequenceEqual(input) || !sink.ToArray().SequenceEqual(input))
            throw new InvalidDataException("Stream data");
        Call(responseFilter, "Dispose");

        var custom = Activator.CreateInstance(From("CefCustomScheme"))!;
        custom.GetType().GetProperty("SchemeName")!.SetValue(custom, "fixture");
        custom.GetType().GetProperty("IsStandard")!.SetValue(custom, true);
        var schemes = Array.CreateInstance(custom.GetType(), 1);
        schemes.SetValue(custom, 0);
        var process = Proxy("IBrowserProcessHandler");
        var app = Call(From("DefaultApp"), ".ctor", process, schemes)!;
        if (!ReferenceEquals(Call(app, "get_BrowserProcessHandler"), process) ||
            ((System.Collections.IEnumerable)Call(app, "get_Schemes")!).Cast<object>().Single() != custom)
            throw new InvalidDataException("App configuration");
        var registrar = Proxy("ISchemeRegistrar");
        Call(app, "OnRegisterCustomSchemes", registrar);
        var added = registrar.calls.Single(c => c.Method == "AddCustomScheme");
        if (!Equals(added.Args[0], "fixture") || !Equals(added.Args[1], custom.GetType().GetProperty("Options")!.GetValue(custom)))
            throw new InvalidDataException("App scheme " + string.Join(",", added.Args));
        Call(app, "Dispose", true);
        if (process.calls.Count(c => c.Method == "Dispose") != 1) throw new InvalidDataException("App disposal");
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
