using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

internal static class ManagedContractProbe
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadErrorMode(uint mode, out uint previous);

    private enum Signal
    {
        [JsonPropertyName("off")] Off,
        [JsonPropertyName("fast-mode")] Fast
    }

    private sealed class Payload
    {
        public int Count { get; set; }
        public string? Label { get; set; }
    }

    internal static void Run(string output)
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.dll"));
        Type From(string name) => assembly.GetType("CefSharp." + name, true)!;
        const BindingFlags declared = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var records = new List<object>();
        void Record(MethodBase member)
        {
            var owner = member.DeclaringType!;
            if (owner.IsConstructedGenericType) owner = owner.GetGenericTypeDefinition();
            records.Add(new { type = owner.FullName, member.Name, id = $"CefSharp/0x{member.MetadataToken:x8}" });
        }
        object? Call(object instance, string name, Type[] signature, params object?[] args)
        {
            var type = instance as Type ?? instance.GetType();
            MethodBase method = name == ".ctor" ? type.GetConstructor(declared & ~BindingFlags.Static, null, signature, null)! :
                type.GetMethod(name, declared, null, signature, null) ?? throw new MissingMethodException(type.FullName, name);
            Record(method);
            try { return method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(instance is Type ? null : instance, args); }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
        void Expect(object? actual, object? expected)
        {
            if (!Equals(actual, expected)) throw new InvalidDataException($"Expected {expected}, observed {actual}");
        }
        void Reject<T>(Action action, string text) where T : Exception
        {
            try { action(); }
            catch (T e) when (e.Message.Contains(text, StringComparison.OrdinalIgnoreCase)) { return; }
            throw new InvalidDataException($"Expected {typeof(T).Name} mentioning {text}");
        }

        Type textType = typeof(string);
        Type typeType = typeof(Type);
        Type optionsType = typeof(JsonSerializerOptions);
        var factoryType = From("Internals.Json.JsonEnumConverterFactory");
        var factory = (JsonConverterFactory)Call(factoryType, ".ctor", [])!;
        Expect(Call(factory, "CanConvert", [typeType], typeof(Signal)), true);
        Expect(Call(factory, "CanConvert", [typeType], typeof(Signal?)), true);
        Expect(Call(factory, "CanConvert", [typeType], typeof(int?)), false);
        Expect(Call(factoryType, "ConvertStringToEnum", [textType, typeType], "fast-mode", typeof(Signal)), Signal.Fast);
        Expect(Call(factoryType, "ConvertEnumToString", [typeof(object)], Signal.Off), "off");
        Reject<JsonException>(() => Call(factoryType, "ConvertStringToEnum", [textType, typeType], "Fast", typeof(Signal)), "Enum");
        var settings = new JsonSerializerOptions();
        var converter = (JsonConverter<Signal>)Call(factory, "CreateConverter", [typeType, optionsType], typeof(Signal), settings)!;
        var converterType = converter.GetType();
        Record(converterType.GetConstructor(Type.EmptyTypes)!);
        settings.Converters.Add(factory);
        Expect(JsonSerializer.Serialize(Signal.Fast, settings), "\"fast-mode\"");
        Expect(JsonSerializer.Deserialize<Signal>("\"fast-mode\"", settings), Signal.Fast);
        Expect(JsonSerializer.Deserialize<Signal?>("null", settings), null);
        Expect(JsonSerializer.Deserialize<Signal?>("\"\"", settings), null);
        Reject<JsonException>(() => JsonSerializer.Deserialize<Signal>("\"missing\"", settings), "Enum");
        var reader = new Utf8JsonReader("\"off\""u8);
        if (!reader.Read()) throw new InvalidDataException("Enum JSON token");
        Expect(converter.Read(ref reader, typeof(Signal), settings), Signal.Off);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) converter.Write(writer, Signal.Fast, settings);
        Expect(System.Text.Encoding.UTF8.GetString(buffer.ToArray()), "\"fast-mode\"");
        Record(converterType.GetMethod("Read", declared)!);
        Record(converterType.GetMethod("Write", declared)!);

        var binderOptions = Call(From("BindingOptions"), "get_DefaultBinder", [])!;
        var binder = binderOptions.GetType().GetProperty("Binder")!.GetValue(binderOptions)!;
        var collection = new object[] { 7d, 11 };
        var converted = (int[])Call(binder, "BindCollection", [typeType, typeType, typeof(object)], typeof(int[]), collection.GetType(), collection)!;
        if (!converted.SequenceEqual(new[] { 7, 11 })) throw new InvalidDataException("Collection binding");
        var source = new Dictionary<string, object> { ["Count"] = 42d, ["Label"] = "fixture" };
        var payload = (Payload)Call(binder, "BindObject", [typeType, typeType, typeof(object)], typeof(Payload), source.GetType(), source)!;
        Expect(payload.Count, 42);
        Expect(payload.Label, "fixture");

        var descriptor = Call(From("Internals.JavascriptCallback"), ".ctor", [])!;
        descriptor.GetType().GetProperty("Id")!.SetValue(descriptor, 0x0102030405060708L);
        descriptor.GetType().GetProperty("BrowserId")!.SetValue(descriptor, 0x11223344);
        descriptor.GetType().GetProperty("FrameId")!.SetValue(descriptor, "frame-3");
        byte[] encoded = (byte[])Call(descriptor, "ToByteArray", [typeof(byte)], (byte)0x7c)!;
        byte[] expectedBytes = [0x7c, 8, 7, 6, 5, 4, 3, 2, 1, 0x44, 0x33, 0x22, 0x11, .. "frame-3"u8];
        if (!encoded.SequenceEqual(expectedBytes)) throw new InvalidDataException("Callback bytes");
        var restored = Call(descriptor.GetType(), "FromBytes", [typeof(byte[])], expectedBytes)!;
        foreach (var property in descriptor.GetType().GetProperties())
            Expect(property.GetValue(restored), property.GetValue(descriptor));

        var tcsType = From("Internals.Tasks.SyncContextTaskCompletionSource`1").MakeGenericType(typeof(int));
        var completion = (TaskCompletionSource<int>)Call(tcsType, ".ctor", [])!;
        var sync = new SynchronizationContext();
        Expect(Call(completion, "get_SyncContext", []), null);
        Call(completion, "set_SyncContext", [typeof(SynchronizationContext)], sync);
        Expect(Call(completion, "get_SyncContext", []), sync);
        Call(completion, "set_SyncContext", [typeof(SynchronizationContext)], [null]);
        Expect(Call(completion, "get_SyncContext", []), null);
        completion.SetResult(42);
        Expect(completion.Task.Result, 42);
        var node = Call(From("DomNode"), ".ctor", [textType, typeof(IDictionary<string, string>)],
            "main", new Dictionary<string, string> { ["id"] = "leaf", ["role"] = "region" })!;
        Expect(Call(node, "ToString", []), "main id:'leaf', role:'region'");
        var noop = Call(From("Callback.NoOpCompletionCallback"), ".ctor", [])!;
        From("ICompletionCallback").GetMethod("OnComplete")!.Invoke(noop, null);
        ((IDisposable)noop).Dispose();
        Expect(From("ICompletionCallback").GetProperty("IsDisposed")!.GetValue(noop), false);

        Type counter = From("Internals.IBrowserRefCounter");
        var normal = Call(From("Internals.BrowserRefCounter"), ".ctor", [])!;
        MethodInfo Action(string name, Type[] signature) => counter.GetMethod(name, signature)!;
        Call(normal, "AppendLineToLog", [textType], "disabled fixture");
        Expect(Action("GetLog", []).Invoke(normal, null), "");
        Action("EnableLogging", []).Invoke(normal, null);
        Call(normal, "AppendLineToLog", [textType], "enabled fixture");
        Expect(Action("GetLog", []).Invoke(normal, null), "enabled fixture" + Environment.NewLine);
        Action("Increment", [typeType]).Invoke(normal, [typeof(Payload)]);
        Expect(counter.GetProperty("Count")!.GetValue(normal), 1);
        Expect(Action("Decrement", [typeType]).Invoke(normal, [typeof(Payload)]), true);
        Expect(counter.GetProperty("Count")!.GetValue(normal), 0);
        Call(normal, "Dispose", []);
        var disabled = Call(From("Internals.NoOpBrowserRefCounter"), ".ctor", [])!;
        Action("Increment", [typeType]).Invoke(disabled, [typeof(Payload)]);
        Expect(counter.GetProperty("Count")!.GetValue(disabled), 0);
        Expect(Action("Decrement", [typeType]).Invoke(disabled, [typeof(Payload)]), false);
        Call(disabled, "Dispose", []);

        var start = From("Internals.GlobalContextInitialized");
        var initialized = (Task<bool>)Call(start, "get_Task", [])!;
        bool? invoked = null;
        Call(start, "ExecuteOrEnqueue", [typeof(Action<bool>)], (Action<bool>)(result => invoked = result));
        var failure = new InvalidOperationException("startup fixture");
        Call(start, "SetException", [typeof(Exception)], failure);
        Expect(initialized.Exception?.InnerException, failure);
        Call(start, "SetResult", [typeof(bool)], true);
        Expect(initialized.Exception?.InnerException, failure);
        Expect(invoked, null);

        string root = Path.Combine(Path.GetDirectoryName(output)!, "check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string installed = Path.Combine(AppContext.BaseDirectory, "d3dcompiler_47.dll");
        string missing = Path.Combine(root, "fixture-missing.exe");
        string locale = Path.Combine(root, "fixture-locale.pak");
        string unrecognized = Path.Combine(root, "fixture-inert.dll");
        try
        {
            Type library = From("CefLibraryHandle");
            Reject<FileNotFoundException>(() => Call(library, ".ctor", [textType], missing), "NotFound");
            File.WriteAllText(unrecognized, "fixture");
            const uint noCriticalErrorDialog = 0x0001;
            if (!SetThreadErrorMode(noCriticalErrorDialog, out uint previous))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                using var invalid = (SafeHandle)Call(library, ".ctor", [textType], unrecognized)!;
                Expect(Call(invalid, "get_IsInvalid", []), true);
            }
            finally
            {
                if (!SetThreadErrorMode(previous, out _))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            using var handle = (SafeHandle)Call(library, ".ctor", [textType], installed)!;
            Expect(Call(handle, "get_IsInvalid", []), false);
            if (!NativeLibrary.TryGetExport(handle.DangerousGetHandle(), "D3DCompile", out _))
                throw new InvalidDataException("Loaded native export");
            handle.Dispose();
            Expect(handle.IsClosed, true);
            Record(library.GetMethod("ReleaseHandle", declared)!);

            var dependencies = From("DependencyChecker");
            Type flag = typeof(bool);
            var minimal = (List<string>)Call(dependencies, "CheckDependencies",
                [flag, flag, textType, textType, textType, textType], false, false, root, root, missing, locale)!;
            var split = (List<string>)Call(dependencies, "CheckDependencies",
                [flag, flag, textType, textType, textType, textType, textType], true, false, root, root, root, missing, locale)!;
            if (!minimal.Contains(missing) || !minimal.Contains(locale) || minimal.Contains(Path.Combine(root, "d3dcompiler_47.dll")) ||
                !split.Contains(Path.Combine(root, "d3dcompiler_47.dll")) || !split.Contains(Path.Combine(root, "libcef.dll")))
                throw new InvalidDataException("Dependency diagnostic");
            Reject<Exception>(() => Call(dependencies, "AssertAllDependenciesPresent", [textType, textType, textType, flag, textType],
                "en-US", root, root, false, missing), "Missing:" + missing);
        }
        finally
        {
            File.Delete(unrecognized);
            Directory.Delete(root);
        }
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
