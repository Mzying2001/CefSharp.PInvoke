using System.Collections;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;

internal static class ManagedUtilityProbe
{
    public sealed class Fixture
    {
        public int HTTPStatusCode { get; set; }
        public int Add(int value) => value + 1;
    }

    public static void Run(string output)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.dll"));
        Type Resolve(string name) => assembly.GetType("CefSharp." + name, true)!;
        var records = new List<object>();
        void Record(MethodBase m) => records.Add(new { type = m.DeclaringType!.FullName, m.Name, id = $"CefSharp/0x{m.MetadataToken:x8}" });
        object? Call(object target, string name, params object?[] args)
        {
            var type = target as Type ?? target.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            MethodBase method = name == ".ctor" ? type.GetConstructors(flags).Single(x => !x.IsStatic && x.GetParameters().Length == args.Length) :
                type.GetMethods(flags).SingleOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length &&
                    m.GetParameters().All(p => args[p.Position] == null || p.ParameterType.IsInstanceOfType(args[p.Position]))) ?? throw new MissingMethodException(type.FullName, name);
            Record(method);
            try { return method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target is Type ? null : target, args); }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
        void Check(object? result, object? expected)
        {
            if (!Equals(result, expected)) throw new InvalidDataException($"Expected {expected}, observed {result}");
        }
        void Reject<T>(Action operation, string phrase = "") where T : Exception
        {
            try { operation(); }
            catch (T e) when (e.Message.Contains(phrase, StringComparison.Ordinal)) { return; }
            throw new InvalidDataException("Expected rejection");
        }

        string[] arguments = ["--flag", "--arg=value", "--custom-scheme=example|Standard"];
        Type parser = Resolve("Internals.CommandLineArgsParser");
        Check(Call(parser, "HasArgument", arguments, "--flag"), true);
        Check(Call(parser, "HasArgument", arguments, "--absent"), false);
        Check(Call(parser, "GetArgumentValue", arguments, "--arg"), "value");
        Check(Call(parser, "GetArgumentValue", arguments, "--absent"), null);
        var schemes = (IList)Call(Resolve("CefCustomScheme"), "ParseCommandLineArguments", (object)arguments)!;
        if (schemes.Count != 1 || !Equals(schemes[0]!.GetType().GetProperty("SchemeName")!.GetValue(schemes[0]), "example"))
            throw new InvalidDataException("Scheme parsing");
        Type merger = Resolve("Internals.CommandLineArgsMerger");
        Call(merger, ".ctor");
        Check(Call(merger, "MergeFeatures", "beta, alpha", "gamma,alpha"), "alpha,beta,gamma");
        Check(Call(merger, "MergeFeatures", "", "gamma"), "gamma");
        var switches = (IDictionary)Call(Resolve("Internals.CommandLineArgDictionary"), ".ctor")!;
        Call(switches, "Add", "disable-gpu");
        Check(switches["disable-gpu"], "");

        Type paths = Resolve("Internals.PathCheck");
        Check(Call(paths, "IsAbsolute", Path.GetFullPath(output)), true);
        Check(Call(paths, "IsAbsolute", "relative/a"), false);
        Call(paths, "AssertAbsolute", Path.GetFullPath(output), "fixture");
        Reject<Exception>(() => Call(paths, "AssertAbsolute", "relative/a", "fixture"), "absolute path");
        Type strings = Resolve("Internals.StringCheck");
        Check(Call(strings, "IsLettersAndNumbers", "Test42"), true);
        Check(Call(strings, "IsLettersAndNumbers", "space here"), false);
        Check(Call(strings, "IsFirstCharacterLowercase", "test"), true);
        Check(Call(strings, "IsFirstCharacterLowercase", "Test"), false);
        var frozen = Call(Resolve("Internals.FreezableBase"), ".ctor")!;
        Call(frozen, "ThrowIfFrozen", "Example");
        Call(frozen, "Freeze");
        Reject<Exception>(() => Call(frozen, "ThrowIfFrozen", "Example"), "Example");
        var headers = (NameValueCollection)Call(Resolve("Internals.HeaderNameValueCollection"), ".ctor")!;
        headers.Add("Fixture", "value");
        Call(headers, "SetReadOnly");
        Reject<NotSupportedException>(() => headers.Add("Fixture", "new"));
        Check(headers["fixture"], "value");
        Check(Call(Resolve("Internals.MimeTypeMapping"), "GetCustomMapping", "woff2"), "font/woff2");

        var converter = Call(Resolve("Internals.BaseTimeConverter"), ".ctor")!;
        var time = Resolve("Internals.CefTimeUtils");
        Call(time, "UseBaseTimeConveter", converter);
        const long epoch = 11644473600000000L;
        Check(Call(time, "FromBaseTimeToNullableDateTime", 0L), null);
        Check(Call(time, "FromBaseTimeToNullableDateTime", epoch), DateTime.UnixEpoch.ToLocalTime());
        Check(Call(time, "FromBaseTimeToDateTime", epoch + 1000000), DateTime.UnixEpoch.AddSeconds(1).ToLocalTime());
        Check(Call(time, "FromDateTimeToBaseTime", DateTime.UnixEpoch), epoch);

        Type rpc = Resolve("Internals.RenderprocessClientFactory");
        Call(rpc, ".ctor");
        Check(Call(rpc, "GetServiceName", 42, 17), "net.pipe://localhost/CefSharpSubProcessProxy/42/17");

        var javascript = Call(Resolve("JavascriptResponse"), ".ctor")!;
        Call(javascript, "set_Result", new[] { 1, 2 });
        if (!((int[])Call(javascript, "get_Result")!).SequenceEqual(new[] { 1, 2 })) throw new InvalidDataException("JavaScript response");
        var expression = Call(Resolve("JavascriptBinding.CamelCaseJavascriptNameConverter"), ".ctor")!;
        var member = typeof(Fixture).GetProperty("HTTPStatusCode");
        foreach (var name in new[] { "ConvertToJavascript", "ConvertReturnedObjectPropertyAndFieldToNameJavascript", "ConvertMemberInfoNameToCamelCase" })
            Check(Call(expression, name, member), "hTTPStatusCode");
        var legacy = Call(Resolve("JavascriptBinding.LegacyCamelCaseJavascriptNameConverter"), ".ctor")!;
        if (legacy == null) throw new InvalidDataException("Legacy converter");
        if (Call(Resolve("JavascriptIgnoreAttribute"), ".ctor") is not Attribute) throw new InvalidDataException("Ignore attribute");

        var ready = Resolve("Internals.GlobalContextInitialized");
        var completion = (Task<bool>)Call(ready, "get_Task")!;
        var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Call(ready, "ExecuteOrEnqueue", (Action<bool>)(ok => initialized.TrySetResult(ok)));
        Check(initialized.Task.IsCompleted, false);
        Call(ready, "SetResult", true);
        Check(completion.GetAwaiter().GetResult(), true);
        Check(initialized.Task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(), true);
        Call(ready, "SetResult", false);
        Check(completion.Result, true);

        var repository = Call(Resolve("Internals.JavascriptObjectRepository"), ".ctor")!;
        Call(repository, "Register", "fixture", new Fixture(), null);
        var objects = (IDictionary)repository.GetType().GetField("objects", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        long id = objects.Keys.Cast<long>().Single();
        try
        {
            foreach (string name in new[] { "Internals.MethodRunnerQueue", "Internals.ConcurrentMethodRunnerQueue" })
            {
                var queue = Call(Resolve(name), ".ctor", repository)!;
                var notification = queue.GetType().GetEvent("MethodInvocationComplete")!;
                var seen = new System.Collections.Concurrent.BlockingCollection<object>();
                try
                {
                    EventHandler<object> receive = (_, args) => seen.Add(Call(args, "get_Result")!);
                    var listener = receive.Method.CreateDelegate(notification.EventHandlerType!, receive.Target);
                    Call(queue, "add_MethodInvocationComplete", listener);
                    foreach (bool publicMethod in new[] { true, false })
                    {
                        var invocation = Call(Resolve("Internals.MethodInvocation"), ".ctor", 7, "frame", id,
                            publicMethod ? "add" : "absent", 13L)!;
                        ((IList)invocation.GetType().GetProperty("Parameters")!.GetValue(invocation)!).Add(41);
                        Call(queue, "Enqueue", invocation);
                        if (!seen.TryTake(out var result, 5000)) throw new TimeoutException(name);
                        object? Read(string prop) => result.GetType().GetProperty(prop)!.GetValue(result);
                        Check(Read("Success"), publicMethod);
                        Check(Read("CallbackId"), 13L);
                        Check(Read("FrameId"), "frame");
                        if (publicMethod) Check(Read("Result"), 42);
                        Call(notification.EventHandlerType!.GetGenericArguments()[0], ".ctor", result);
                    }
                    Call(queue, "remove_MethodInvocationComplete", listener);
                }
                finally { Call(queue, "Dispose"); }
            }
        }
        finally { Call(repository, "Dispose"); }

        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
