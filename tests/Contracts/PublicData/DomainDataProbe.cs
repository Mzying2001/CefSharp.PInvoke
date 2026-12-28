using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using System.Text.Json;

internal static class DomainDataProbe
{
    public class Registration : DispatchProxy
    {
        public int Disposals;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "Dispose") throw new InvalidOperationException(method.Name);
            Disposals++;
            return null;
        }
    }

    public static void Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.Core.dll")));
        Type Resolve(string name) => assembly.GetType("CefSharp.DevTools." + name, true)!;
        var rows = new List<object>();
        object? Invoke(MethodBase m, object? target, params object?[] args)
        {
            var value = m is ConstructorInfo ctor ? ctor.Invoke(args) : m.Invoke(target, args);
            rows.Add(new { type = m.DeclaringType!.FullName, m.Name, id = $"CefSharp.Core/0x{m.MetadataToken:x8}" });
            return value;
        }
        object Create(string name) => Invoke(Resolve(name).GetConstructor(Type.EmptyTypes)!, null)!;
        void Set(object target, string name, object value)
        {
            var property = target.GetType().GetProperty(name)!;
            Invoke(property.SetMethod!, target, value);
            if (!Equals(Invoke(property.GetMethod!, target), value)) throw new InvalidDataException(name);
        }

        var response = Create("DevToolsMethodResponse");
        Set(response, "MessageId", 42);
        Set(response, "Success", true);
        Set(response, "ResponseAsJsonString", "{}");
        var error = Create("DevToolsDomainErrorResponse");
        Set(error, "MessageId", 37);
        var exception = Resolve("DevToolsClientException");
        var inner = new InvalidOperationException();
        foreach (var args in new object[][] { [], ["message"], ["message", inner], ["message", error] })
        {
            var ctor = exception.GetConstructors().Single(c => c.GetParameters().Length == args.Length &&
                c.GetParameters().All(p => p.ParameterType.IsInstanceOfType(args[p.Position])));
            var ex = (Exception)Invoke(ctor, null, args)!;
            if (args.Length > 0 && ex.Message != "message") throw new InvalidDataException("Message");
            var details = Invoke(exception.GetProperty("Response")!.GetMethod!, ex);
            if (ex.InnerException != args.OfType<Exception>().SingleOrDefault() || details != args.SingleOrDefault(x => x == error))
                throw new InvalidDataException("Error details");
        }
#pragma warning disable SYSLIB0050, SYSLIB0051 // Exercise the compatibility constructor.
        var info = new SerializationInfo(exception, new FormatterConverter());
        new Exception("serialized").GetObjectData(info, default);
        var restore = exception.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(SerializationInfo), typeof(StreamingContext)], null)!;
        if (((Exception)Invoke(restore, null, info, default(StreamingContext))!).Message != "serialized")
            throw new InvalidDataException("Exception serialization");
#pragma warning restore SYSLIB0050, SYSLIB0051
        var filter = Create("Target.TargetFilter");
        Set(filter, "Type", "page");
        Set(filter, "Exclude", true);
        Set(Create("Tracing.TraceConfig"), "MemoryDumpConfig", Create("Tracing.MemoryDumpConfig"));

        var headers = Create("Network.Headers");
        object? Header(string method, params object?[] args) => Invoke(headers.GetType().GetMethod(method)!, headers, args);
        Header("SetCommaSeparatedValues", "Accept", new[] { "one", "two" });
        Header("AppendCommaSeparatedValues", "Accept", new[] { "three" });
        if (!((string[])Header("GetCommaSeparatedValues", "Accept")!).SequenceEqual(new[] { "one", "two", "three" }) ||
            ((IDictionary<string, string>)Header("ToDictionary")!)["Accept"] != "one,two,three")
            throw new InvalidDataException("Header values");
        object?[] lookup = ["Accept", null];
        if (!Equals(Header("TryGetValues", lookup), true) || lookup[1] is not string[] { Length: > 0 } ||
            !Equals(Header("TryGetValues", "Missing", null), false)) throw new InvalidDataException("Header lookup");

        foreach (var (name, property) in new[]
        {
            ("Network.Response", "RequestHeaders"), ("Network.WebSocketResponse", "RequestHeaders"),
            ("Network.SignedExchangeHeader", "ResponseHeaders")
        })
            Set(Create(name), property, headers);

        var domain = Resolve("DevToolsDomainBase");
        var module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("DomainFixture"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Fixture");
        object Construct(Type parent)
        {
            var builder = module.DefineType("Minimal" + parent.Name, TypeAttributes.Public, parent);
            builder.DefineDefaultConstructor(MethodAttributes.Public);
            var instance = Activator.CreateInstance(builder.CreateType()!)!;
            var ctor = parent.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null, Type.EmptyTypes, null)!;
            rows.Add(new { type = parent.FullName, ctor.Name, id = $"CefSharp.Core/0x{ctor.MetadataToken:x8}" });
            return instance;
        }
        var instance = Construct(domain);
        Construct(Resolve("DevToolsDomainEventArgsBase"));
        var baseEntity = Resolve("DevToolsDomainEntityBase");
        Construct(baseEntity);
        var origin = Create("Network.CookieParam");
        origin.GetType().GetProperty("Name")!.SetValue(origin, "test");
        origin.GetType().GetProperty("Value")!.SetValue(origin, "one");
        var dictionary = (IDictionary<string, object>)Invoke(baseEntity.GetMethod("ToDictionary")!, origin)!;
        if (!Equals(dictionary["name"], "test") || !Equals(dictionary["value"], "one"))
            throw new InvalidDataException("Entity conversion");
        var baseResponse = Resolve("DevToolsDomainResponseBase");
        var conversion = Construct(baseResponse);
        if (!((byte[])Invoke(baseResponse.GetMethod("Convert")!, conversion, "AAH/")!).SequenceEqual(new byte[] { 0, 1, 255 }))
            throw new InvalidDataException("Response conversion");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var method in domain.GetMethods(flags))
        {
            var parameter = method.GetParameters().Single().ParameterType;
            if (method.Name == "EnumToString")
            {
                var type = parameter.GetElementType() ?? Resolve("Emulation.DisabledImageType");
                var values = Enum.GetValues(type);
                string Expected(object value) => type.GetField(value.ToString()!)!.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name;
                if (parameter.IsArray)
                {
                    var actual = (IEnumerable<string>)Invoke(method, instance, (object)values)!;
                    if (!actual.SequenceEqual(values.Cast<object>().Select(Expected))) throw new InvalidDataException(type.Name);
                }
                else if (!Equals(Invoke(method, instance, values.GetValue(0)), Expected(values.GetValue(0)!)))
                    throw new InvalidDataException("Enum");
            }
            else if (method.Name == "ToBase64String")
            {
                object data = parameter == typeof(byte[]) ? new byte[] { 0, 1, 255 } : new byte[][] { [0], [1, 255] };
                if (parameter == typeof(byte[]))
                {
                    if (!Equals(Invoke(method, instance, data), "AAH/")) throw new InvalidDataException("Base64");
                }
                else
                {
                    try
                    {
                        Invoke(method, instance, data);
                        throw new InvalidDataException("Unexpected jagged array support");
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException is NotImplementedException)
                    {
                        rows.Add(new { type = domain.FullName, method.Name, id = $"CefSharp.Core/0x{method.MetadataToken:x8}",
                            unsupported = ex.InnerException.Message });
                    }
                }
            }
        }
        var clientType = Resolve("DevToolsClient");
        var client = (IDisposable)Invoke(clientType.GetConstructors().Single(), null, (object?)null)!;
        var register = clientType.GetMethod("SetDevToolsObserverRegistration")!;
        var observed = (Registration)DispatchProxy.Create(register.GetParameters()[0].ParameterType, typeof(Registration));
        Invoke(register, client, observed);
        try
        {
            Set(client, "SyncContext", new SynchronizationContext());
            Set(client, "CaptureSyncContext", false);
            Invoke(clientType.GetProperty("SyncContext")!.SetMethod!, client, (object?)null);
            const string eventName = "Page.domContentEventFired";
            const string json = "{\"timestamp\":123.5}";
            var observer = clientType.GetInterfaces().Single(t => t.Name == "IDevToolsMessageObserver");
            void Send(string text)
            {
                using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
                observer.GetMethod("OnDevToolsEvent")!.Invoke(client, [null, eventName, stream]);
            }
            var raw = new List<object>();
            var errors = new List<object>();
            var typed = new List<object>();
            Delegate Listener(Type signature, List<object> list)
            {
                EventHandler<object> handler = (_, args) => list.Add(args);
                return handler.Method.CreateDelegate(signature, handler.Target);
            }
            var rawEvent = clientType.GetEvent("DevToolsEvent")!;
            var errorEvent = clientType.GetEvent("DevToolsEventError")!;
            var eventType = Resolve("Page.DomContentEventFiredEventArgs");
            var onRaw = Listener(rawEvent.EventHandlerType!, raw);
            var onError = Listener(errorEvent.EventHandlerType!, errors);
            var onTyped = Listener(typeof(EventHandler<>).MakeGenericType(eventType), typed);
            var add = clientType.GetMethod("AddEventHandler")!.MakeGenericMethod(eventType);
            var remove = clientType.GetMethod("RemoveEventHandler")!.MakeGenericMethod(eventType);
            Invoke(rawEvent.AddMethod!, client, onRaw);
            Invoke(errorEvent.AddMethod!, client, onError);
            Invoke(add, client, eventName, onTyped);
            Send(json);
            object? Read(object args, string name) => args.GetType().GetProperty(name)!.GetValue(args);
            if (!Equals(Read(raw.Single(), "EventName"), eventName) ||
                !Equals(Read(raw.Single(), "ParametersAsJsonString"), json) ||
                !Equals(Read(typed.Single(), "Timestamp"), 123.5)) throw new InvalidDataException("Event");
            Send("{");
            if (Read(errors.Single(), "Exception") is not Exception || typed.Count != 1)
                throw new InvalidDataException("Event error");
            if (!Equals(Invoke(remove, client, eventName, onTyped), false)) throw new InvalidDataException("Remove");
            Invoke(rawEvent.RemoveMethod!, client, onRaw);
            Invoke(errorEvent.RemoveMethod!, client, onError);
            int before = raw.Count;
            Send(json);
            if (typed.Count != 1 || raw.Count != before) throw new InvalidDataException("Unsubscribe");
        }
        finally { Invoke(clientType.GetMethod("Dispose")!, client); }
        if (observed.Disposals != 1) throw new InvalidDataException("Observer disposal");
        File.WriteAllText(output, JsonSerializer.Serialize(rows));
    }
}
