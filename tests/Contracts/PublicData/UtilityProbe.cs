using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;

public class UtilityProbe : DispatchProxy
{
    public string Url = "";

    public int Disposals;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_Url") return Url;
        if (method.Name != "Dispose") throw new InvalidOperationException(method.Name);
        Disposals++;
        return null;
    }

    public static void Run(string output) => Observe(output).GetAwaiter().GetResult();

    private static async Task Observe(string output)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.dll"));
        Type TypeOf(string name) => assembly.GetType("CefSharp." + name, true)!;
        var records = new List<object>();
        object? Call(object target, string name, params object?[] args)
        {
            var type = target as Type ?? target.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodBase member = name == ".ctor" ? type.GetConstructors(flags).Single(c => c.GetParameters().Length == args.Length) :
                type.GetMethods(flags).Single(m => m.Name == name && m.GetParameters().Length == args.Length);
            if (member is MethodInfo { IsGenericMethodDefinition: true } generic)
                member = generic.MakeGenericMethod(typeof(int));
            var value = member is ConstructorInfo ctor ? ctor.Invoke(args) : member.Invoke(target is Type ? null : target, args);
            var owner = member.DeclaringType!;
            if (owner.IsConstructedGenericType) owner = owner.GetGenericTypeDefinition();
            records.Add(new { type = owner.FullName, member.Name, id = $"CefSharp/0x{member.MetadataToken:x8}" });
            return value;
        }
        void Expect(object? actual, object? expected)
        {
            if (!Equals(actual, expected)) throw new InvalidDataException($"Expected {expected}, observed {actual}");
        }

        var repo = Call(TypeOf("Internals.PendingTaskRepository`1").MakeGenericType(typeof(int)), ".ctor")!;
        var normal = (KeyValuePair<long, TaskCompletionSource<int>>)Call(repo, "CreatePendingTask", "frame", null)!;
        Expect(Call(repo, "RemovePendingTask", "missing", normal.Key), null);
        Expect(Call(repo, "RemovePendingTask", "frame", normal.Key), normal.Value);
        normal.Value.SetResult(17);
        Expect(await normal.Value.Task.WaitAsync(TimeSpan.FromSeconds(2)), 17);
        Expect(Call(repo, "RemovePendingTask", "frame", normal.Key), null);
        var callback = (KeyValuePair<long, TaskCompletionSource<int>>)Call(repo, "CreateJavascriptCallbackPendingTask", "frame", 35L, null)!;
        Expect(Call(repo, "RemoveJavascriptCallbackPendingTask", "frame", callback.Key), callback.Value);
        callback.Value.SetResult(35);

        var one = (KeyValuePair<long, TaskCompletionSource<int>>)Call(repo, "CreatePendingTask", "a", null)!;
        var two = (KeyValuePair<long, TaskCompletionSource<int>>)Call(repo, "CreatePendingTask", "b", null)!;
        Call(repo, "CancelPendingTasks", "a");
        if (!one.Value.Task.IsCanceled || two.Value.Task.IsCompleted) throw new InvalidDataException("Frame cancellation");
        Call(repo, "CancelPendingTasks");
        if (!two.Value.Task.IsCanceled) throw new InvalidDataException("Repository cancellation");

        var timeout = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timed = Call(TypeOf("Internals.TaskExtensions"), "WithTimeout", timeout, TimeSpan.FromMilliseconds(30),
            (Action)(() => called.TrySetResult(true)));
        Expect(timed, timeout);
        await called.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (!timeout.Task.IsCompleted) throw new InvalidDataException("Timeout");

        var thread = TypeOf("Internals.CefThread");
        Expect(Call(thread, "get_CanExecuteOnUiThread"), false);
        int initialized = 0;
        EventHandler handler = (_, _) => initialized++;
        Call(thread, "add_Initialized", handler);
        var factory = new TaskFactory(TaskScheduler.Default);
        Func<bool> onThread = () => false;
        Call(thread, "Initialize", factory, onThread);
        Expect(Call(thread, "get_UiThreadTaskFactory"), factory);
        Expect(Call(thread, "get_CurrentOnUiThreadDelegate"), onThread);
        Expect(Call(thread, "get_CanExecuteOnUiThread"), true);
        Expect(Call(thread, "get_CurrentlyOnUiThread"), false);
        Expect(initialized, 1);
        var typed = thread.GetMethods().Single(m => m.Name == "ExecuteOnUiThread" && m.IsGenericMethodDefinition).MakeGenericMethod(typeof(int));
        Expect(await ((Task<int>)typed.Invoke(null, [(Func<int>)(() => 42)])!).WaitAsync(TimeSpan.FromSeconds(2)), 42);
        records.Add(new { type = thread.FullName, typed.Name, id = $"CefSharp/0x{typed.MetadataToken:x8}" });
        int calls = 0;
        var action = thread.GetMethod("ExecuteOnUiThread", [typeof(Action)])!;
        await ((Task)action.Invoke(null, [(Action)(() => calls++)])!).WaitAsync(TimeSpan.FromSeconds(2));
        Expect(calls, 1);
        records.Add(new { type = thread.FullName, action.Name, id = $"CefSharp/0x{action.MetadataToken:x8}" });
        Call(thread, "remove_Initialized", handler);
        Call(thread, "Initialize", factory, onThread);
        Expect(initialized, 1);
        Call(thread, "Shutdown");
        Expect(Call(thread, "get_HasShutdown"), true);
        Expect(Call(thread, "get_CanExecuteOnUiThread"), false);

        var html = TypeOf("Web.HtmlString");
        const string page = "<p>测试 & +</p>";
        var htmlInstance = Call(html, ".ctor", page, true, "utf-8")!;
        string Decode(object instance)
        {
            var uri = (string)Call(instance, "ToDataUriString")!;
            int comma = uri.IndexOf(',');
            return uri[..comma].EndsWith(";base64", StringComparison.Ordinal)
                ? Encoding.UTF8.GetString(Convert.FromBase64String(uri[(comma + 1)..]))
                : Uri.UnescapeDataString(uri[(comma + 1)..]);
        }
        Expect(Decode(htmlInstance), page);
        var fromString = Call(html, "op_Explicit", page)!;
        Expect(Decode(fromString), page);
        string path = output + ".html";
        File.WriteAllText(path, page);
        try
        {
            var fromFile = Call(html, "FromFile", path)!;
            Expect(Decode(fromFile), page);
        }
        finally { File.Delete(path); }
        var json = TypeOf("Web.JsonString");
        var configured = Call(json, ".ctor", "{\"value\":42}")!;
        Expect(Call(configured, "get_Json"), "{\"value\":42}");
        Expect(Call(configured, "ToString"), "{\"value\":42}");
        var serialized = Call(json, "FromObject", new[] { 3, 5 }, null)!;
        Expect(Call(serialized, "get_Json"), "[3,5]");

        var resource = TypeOf("ResourceRequestHandlerFactory");
        var factoryInstance = Call(resource, ".ctor", StringComparer.OrdinalIgnoreCase)!;
        var handlers = (IDictionary)Call(factoryInstance, "get_Handlers")!;
        const string url = "https://fixture.invalid/path";
        var bytes = new byte[] { 1, 3, 7 };
        Expect(Call(factoryInstance, "RegisterHandler", url, bytes, "text/plain", true), true);
        Expect(handlers.Count, 1);
        var request = (UtilityProbe)Create(TypeOf("IRequest"), typeof(UtilityProbe));
        request.Url = url.ToUpperInvariant();
        var route = Call(factoryInstance, "GetResourceRequestHandler", null, null, null, request, true, false, "", false)!;
        var routeMethod = TypeOf("IResourceRequestHandler").GetMethod("GetResourceHandler")!;
        using var payload = (IDisposable)routeMethod.Invoke(route, [null, null, null, request])!;
        if (!((byte[])payload.GetType().GetProperty("Data")!.GetValue(payload)!).SequenceEqual(bytes))
            throw new InvalidDataException("Resource payload");
        Expect(handlers.Count, 0);
        Expect(request.Disposals, 1);
        Expect(Call(factoryInstance, "UnregisterHandler", url), false);
        Expect(Call(factoryInstance, "RegisterHandler", url, bytes, "text/plain", false), true);
        Expect(Call(factoryInstance, "UnregisterHandler", url), true);
        Expect(handlers.Count, 0);

        var error = Enum.Parse(TypeOf("CefErrorCode"), "None");
        var navigation = Call(TypeOf("WaitForNavigationAsyncResponse"), ".ctor", error, 200)!;
        Expect(Call(navigation, "get_Success"), true);
        Expect(Call(navigation, "get_ErrorCode"), error);
        Expect(Call(navigation, "get_HttpStatusCode"), 200);
        Expect(Call(Call(TypeOf("WaitForNavigationAsyncResponse"), ".ctor", error, 404)!, "get_Success"), false);
        var addresses = new List<string> { "127.0.0.1" };
        var resolved = Call(TypeOf("ResolveCallbackResult"), ".ctor", error, addresses)!;
        Expect(Call(resolved, "get_Result"), error);
        Expect(Call(resolved, "get_ResolvedIpAddresses"), addresses);
        var cookie = Call(TypeOf("Cookie"), ".ctor")!;
        long ticks = 11644473601000000L;
        Call(cookie, "SetCreationDate", ticks);
        Call(cookie, "SetLastAccessDate", ticks + 1000000);
        Expect(Call(cookie, "get_Creation"), DateTime.UnixEpoch.AddSeconds(1).ToLocalTime());
        Expect(Call(cookie, "get_LastAccess"), DateTime.UnixEpoch.AddSeconds(2).ToLocalTime());
        Expect(Call(TypeOf("Internals.IntPtrExtensions"), "CastToInt32", new IntPtr(123)), 123);

        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
