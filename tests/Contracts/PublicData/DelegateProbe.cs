using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;

internal static class DelegateProbe
{
    public static void Run(string output)
    {
        string[] families =
        [
            "CefSharp.Core|Fluent.|CanDownloadDelegate,OnBeforeDownloadDelegate,OnDownloadUpdatedDelegate,GetAuthCredentialsDelegate,OnDownloadDataDelegate,OnDownloadProgressDelegate,OnRequestCompleteDelegate,OnUploadProgressDelegate",
            "CefSharp.Wpf|Wpf.Experimental.|LifeSpanHandlerOnBeforePopupCreatedDelegate,LifeSpanHandlerOnPopupCreatedDelegate,LifeSpanHandlerOnPopupBrowserCreatedDelegate,LifeSpanHandlerOnPopupDestroyedDelegate,LifeSpanHandlerCreatePopupChromiumWebBrowser",
            "CefSharp.WinForms|WinForms.Handler.|OnBeforePopupCreatedDelegate,OnPopupCreatedDelegate,OnPopupBrowserCreatedDelegate,OnPopupDestroyedDelegate,CreatePopupChromiumHostControl"
        ];
        var rows = new List<object>();
        foreach (var family in families)
        {
            var parts = family.Split('|');
            var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, parts[0] + ".dll"));
            foreach (var name in parts[2].Split(','))
            {
                var type = assembly.GetType("CefSharp." + parts[1] + name, true)!;
                var invoke = type.GetMethod("Invoke")!;
                var parameters = invoke.GetParameters();
                var signature = parameters.Select(p => Expression.Parameter(p.ParameterType)).ToArray();
                int calls = 0;
                var original = parameters.Select(p => Sample(Element(p), p.Position)).ToArray();
                var expected = (object?[])original.Clone();
                Action<object?[]> receive = args =>
                {
                    if (!args.SequenceEqual(expected)) throw new InvalidDataException(type.FullName);
                    calls++;
                };
                var body = new List<Expression>
                {
                    Expression.Invoke(Expression.Constant(receive), Expression.NewArrayInit(typeof(object),
                        signature.Select(p => Expression.Convert(p, typeof(object)))))
                };
                foreach (var p in parameters.Where(p => p.ParameterType.IsByRef))
                {
                    var value = Sample(Element(p), p.Position + 10);
                    body.Add(Expression.Assign(signature[p.Position], Expression.Constant(value, Element(p))));
                }
                var result = Sample(invoke.ReturnType, 7);
                body.Add(invoke.ReturnType == typeof(void) ? Expression.Empty() : Expression.Constant(result, invoke.ReturnType));
                var target = Expression.Lambda(type, Expression.Block(body), signature).Compile();

                var ctor = type.GetConstructor([typeof(object), typeof(IntPtr)])!;
                var construct = new DynamicMethod("CopyDelegate", typeof(Delegate), [type]);
                var il = construct.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldvirtftn, invoke);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Ret);
                var instance = (Delegate)construct.Invoke(null, [target])!;
                Record(ctor, "bound");
                if (!Equals(invoke.Invoke(instance, original), result) || calls != 1 ||
                    parameters.Where(p => p.ParameterType.IsByRef).Any(p =>
                        !Equals(original[p.Position], Sample(Element(p), p.Position + 10))))
                    throw new InvalidDataException(type.FullName + " invoke");
                Record(invoke, "forwarded");

                foreach (var methodName in new[] { "BeginInvoke", "EndInvoke" })
                {
                    var method = type.GetMethod(methodName)!;
                    var args = method.GetParameters().Select(p => Sample(Element(p), p.Position)).ToArray();
                    try
                    {
                        method.Invoke(instance, args);
                        throw new InvalidDataException(type.FullName + " asynchronous delegate");
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is PlatformNotSupportedException)
                    {
                        Record(method, "PlatformNotSupportedException");
                    }
                }

                void Record(MethodBase method, string result) => rows.Add(new { type = type.FullName, method.Name,
                    id = $"{parts[0]}/0x{method.MetadataToken:x8}", result });
            }
        }
        if (rows.Count != 72) throw new InvalidDataException("Delegate count");
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }

    private static Type Element(ParameterInfo parameter) => parameter.ParameterType.IsByRef
        ? parameter.ParameterType.GetElementType()! : parameter.ParameterType;

    private static object? Sample(Type type, int index)
    {
        if (type == typeof(void)) return null;
        if (type == typeof(string)) return "sample-" + index;
        if (type == typeof(bool)) return index < 10;
        if (type == typeof(int)) return 42 + index;
        if (type == typeof(long)) return 60L + index;
        if (type == typeof(IntPtr)) return new IntPtr(index);
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
