using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.Json.Nodes;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using CefSharp.PInvoke.ContractExtractor;

#if LIVE_PROTOCOL
if (args is ["--stylus", var stylusOutput])
{
    AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
    try { DesktopControlStateProbe.Run(stylusOutput, stylus: true); }
    catch (Exception error)
    {
        File.WriteAllText(stylusOutput + ".error", error.ToString());
        Environment.ExitCode = 1;
    }
    return;
}
if (args is ["--self-host", var selfHostOutput])
{
    SelfHostProbe.Run(selfHostOutput);
    return;
}
if (args.Any(arg => arg.StartsWith("--type=", StringComparison.Ordinal)) &&
    Environment.GetEnvironmentVariable(SelfHostProbe.Trace) is string trace)
{
    Environment.ExitCode = SelfHostProbe.Child(args, trace);
    return;
}
#endif

if (args is ["--callbacks-fluent", var fluentOutput])
{
    try { FluentHandlerProbe.Run(fluentOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(fluentOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--delegates", var delegateOutput])
{
    try { DelegateProbe.Run(delegateOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(delegateOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--managed-utilities", var managedUtilityOutput])
{
    try { ManagedUtilityProbe.Run(managedUtilityOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(managedUtilityOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--managed-contracts", var managedContractOutput])
{
    try { ManagedContractProbe.Run(managedContractOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(managedContractOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--utilities", var utilitiesOutput])
{
    try { UtilityProbe.Run(utilitiesOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(utilitiesOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--views", var viewKind, var viewOutput])
{
    ViewProbe.Run(viewKind, viewOutput);
    return;
}

if (args is ["--globals", var globalLayer, var globalMode, var globalOutput])
{
    GlobalProbe.Run(globalLayer, globalMode, globalOutput);
    return;
}

#if LIVE_PROTOCOL
if (args is ["--parent-monitor-sentinel"])
{
    Console.ReadLine();
    return;
}

if (args is ["--parent-monitor-child", var monitoredPid])
{
    RuntimeCleanupProbe.WaitForParentExit(int.Parse(monitoredPid, System.Globalization.CultureInfo.InvariantCulture));
    return;
}

if (args is ["--self-host-primary-check"])
{
    RuntimeCleanupProbe.CheckSelfHostPrimaryProcess();
    return;
}

if (args is ["--wpf-keyboard", var wpfKeyboardOutput])
{
    try { WpfKeyboardProbe.Run(wpfKeyboardOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(wpfKeyboardOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--live-document", var liveDocumentOutput])
{
    try { LiveDocumentProbe.Run(liveDocumentOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(liveDocumentOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--desktop-control-state", var desktopControlStateOutput])
{
    try { DesktopControlStateProbe.Run(desktopControlStateOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(desktopControlStateOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--folder-download", var folderDownloadOutput])
{
    try { FolderDownloadProbe.Run(folderDownloadOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(folderDownloadOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--winforms-window", var winFormsWindowOutput])
{
    try { WinFormsWindowProbe.Run(winFormsWindowOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(winFormsWindowOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--desktop-popup", var desktopPopupOutput])
{
    try { DesktopPopupProbe.Run(desktopPopupOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(desktopPopupOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--handler-lifetime", var handlerLifetimeOutput])
{
    try { HandlerLifetimeProbe.Run(handlerLifetimeOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(handlerLifetimeOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--runtime-cleanup", var runtimeCleanupOutput])
{
    try { RuntimeCleanupProbe.Run(runtimeCleanupOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(runtimeCleanupOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--desktop-input-data", var desktopInputOutput])
{
    try { DesktopInputDataProbe.Run(desktopInputOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(desktopInputOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--live-events" or "--live-storage" or "--socket-target" or "--bluetooth-target", var profileProbeOutput])
{
    try { Environment.ExitCode = TemporaryBrowserProfile.Run(args[0], profileProbeOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(profileProbeOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--profile-probe", var probe, var reportPath, var profilePath])
{
    try
    {
        switch (probe)
        {
            case "--socket-target": SocketTargetProbe.Run(reportPath, profilePath); break;
            case "--bluetooth-target": BluetoothTargetProbe.Run(reportPath, profilePath); break;
            case "--live-events": LiveProtocolEventProbe.Run(reportPath, profilePath); break;
            case "--live-storage": LiveStorageProbe.Run(reportPath, profilePath); break;
            default: throw new ArgumentException(probe);
        }
    }
    catch (Exception ex)
    {
        File.WriteAllText(reportPath + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--offscreen-lifecycle", var offScreenLifecycleOutput])
{
    try { OffScreenLifecycleProbe.Run(offScreenLifecycleOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(offScreenLifecycleOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--request-context", var requestContextOutput])
{
    try { RequestContextProbe.Run(requestContextOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(requestContextOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--extension-dispatch", var extensionDispatchOutput])
{
    try { ExtensionDispatchProbe.Run(extensionDispatchOutput); }
    catch (Exception ex)
    {
        File.WriteAllText(extensionDispatchOutput + ".error", ex.ToString());
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--accessibility" or "--host-control", var accessibilityOutput])
{
    ControlProbe.Run(accessibilityOutput, args[0]);
    return;
}

if (args is ["--url-requests", var requestsOutput])
{
    UrlRequestProbe.Run(requestsOutput);
    return;
}

if (args is ["--extensions", var extensionOutput])
{
    ExtensionProbe.Run(extensionOutput);
    return;
}

if (args is ["--live-protocol", var liveOutput])
{
    LiveProtocolProbe.Run(liveOutput);
    return;
}
#endif

if (args is ["--event-stream", var eventPath, var eventSamples, var eventOutput])
{
    EventStreamProbe.Run(eventPath, eventSamples, eventOutput);
    return;
}

if (args is ["--domain-data", var domainPath, var domainOutput])
{
    DomainDataProbe.Run(domainPath, domainOutput);
    return;
}

if (args is ["--binding-members", var memberPath, var memberOutput])
{
    BindingMemberProbe.Run(memberPath, memberOutput);
    return;
}

if (args is ["--fields", var fieldPath, var fieldOutput])
{
    FieldProbe.Run(fieldPath, fieldOutput);
    return;
}

if (args is ["--callbacks", var callbackPath, var callbackOutput])
{
    CallbackProbe.Run(callbackPath, callbackOutput).GetAwaiter().GetResult();
    return;
}

if (args is ["--values", var valuePath, var valueOutput])
{
    ValueProbe.Run(valuePath, valueOutput);
    return;
}

if (args is ["--message-binding", var bindingPath, var bindingOutput])
{
    MessageBindingProbe.Run(bindingPath, bindingOutput);
    return;
}

if (args is ["--launch-settings", var launchPath, var launchOutput])
{
    LaunchSettingsProbe.Run(launchPath, launchOutput);
    return;
}

if (args is ["--controls" or "--payloads" or "--objects" or "--native-windows" or "--render-handlers", var controlOutput])
{
    ControlProbe.Run(controlOutput, args[0]);
    return;
}

if (args is ["--resources", var resourcePath, var resourceOutput])
{
    ResourceProbe.Run(resourcePath, resourceOutput);
    return;
}

if (args is ["--structs", var structPath, var structOutput])
{
    StructProbe.Run(structPath, structOutput);
    return;
}

if (args is ["--settings", var settingsPath, var settingsOutput])
{
    SettingsProbe.Run(settingsPath, settingsOutput);
    return;
}

if (args is ["--wire", var inputsPath, var samplesPath, var wireOutput])
{
    WireProbe.Run(inputsPath, samplesPath, wireOutput);
    return;
}

if (args is ["--managed", var directory, var outputPath])
{
    ManagedProbe.Run(directory, outputPath);
    return;
}

if (args is ["--designer", var inputs, var designerOutput, var server])
{
    var controls = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(inputs, "CefSharp.WinForms.dll")));
    var designer = DesignerProbe.Verify(controls, server);
    File.WriteAllText(designerOutput, JsonSerializer.Serialize(designer));
    return;
}

var names = new SignatureNames();
var methods = new List<object>();
var hashes = new Dictionary<string, string>();
foreach (var path in Directory.GetFiles(args[0], "CefSharp*.dll"))
{
    var file = Path.GetFileNameWithoutExtension(path);
    hashes[file] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    using var pe = new PEReader(File.OpenRead(path));
    var reader = pe.GetMetadataReader();
    foreach (var handle in reader.MethodDefinitions)
    {
        var method = reader.GetMethodDefinition(handle);
        var owner = names.GetTypeFromDefinition(reader, method.GetDeclaringType(), 0);
        var name = owner + "::" + reader.GetString(method.Name);
        var edges = new List<string>();
        if (method.RelativeVirtualAddress != 0 && (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL)
        {
            foreach (int token in MemberLinks.Calls(pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!))
            {
                EntityHandle target = MetadataTokens.EntityHandle(token);
                if (target.Kind == HandleKind.MethodSpecification)
                    target = reader.GetMethodSpecification((MethodSpecificationHandle)target).Method;
                if (target.Kind == HandleKind.MethodDefinition)
                    edges.Add(file + "/" + SignatureNames.Token(target));
                if (target.Kind != HandleKind.MemberReference) { continue; }
                var reference = reader.GetMemberReference((MemberReferenceHandle)target);
                if (reference.Parent.Kind != HandleKind.TypeReference) { continue; }
                var type = names.GetTypeFromReference(reader, (TypeReferenceHandle)reference.Parent, 0);
                if (!type.StartsWith("[CefSharp", StringComparison.Ordinal)) { continue; }
                var prefix = type[..(type.IndexOf(']') + 1)];
                var signature = SignatureNames.Format(reference.DecodeMethodSignature(names, null)).Replace(prefix, "");
                edges.Add(type + "::" + reader.GetString(reference.Name) + "|" + signature);
            }
        }
        foreach (var h in method.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(h);
            if (attr.Constructor.Kind != HandleKind.MemberReference) { continue; }
            var parent = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference ||
                !names.GetTypeFromReference(reader, (TypeReferenceHandle)parent, 0).EndsWith(".AsyncStateMachineAttribute")) { continue; }
            var value = reader.GetBlobReader(attr.Value);
            if (value.ReadUInt16() == 1)
                edges.Add("state:" + value.ReadSerializedString()?.Split(',')[0] + "::MoveNext");
        }
        methods.Add(new { file, token = SignatureNames.Token(handle), name,
            signature = SignatureNames.Format(method.DecodeSignature(names, null)), edges });
    }
}
File.WriteAllText(Path.Combine(args[1], "graph.json"), JsonSerializer.Serialize(new { hashes, methods }));

var constants = new List<object>();
var output = new List<object>();
using var api = JsonDocument.Parse(File.ReadAllText(args[2]));
foreach (var file in new[] { "CefSharp", "CefSharp.Core.Runtime", "CefSharp.Core", "CefSharp.OffScreen", "CefSharp.Wpf", "CefSharp.WinForms" })
{
    var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(args[0], file + ".dll")));
    if (file == "CefSharp.Core") ProtocolProbe.Run(assembly, Path.Combine(args[1], "protocol.json"));
    var source = api.RootElement.GetProperty("assemblies").EnumerateArray().Single(a =>
        a.GetProperty("asset").GetProperty("role").GetString() == "reference" &&
        Path.GetFileNameWithoutExtension(a.GetProperty("asset").GetProperty("path").GetString()) == file);
    foreach (var entry in source.GetProperty("types").EnumerateArray().Where(e => e.GetProperty("visible").GetBoolean()))
    {
        var typeName = entry.GetProperty("name").GetString()!;
        Type t;
        try { t = assembly.GetType(typeName, true)!; }
        catch (FileNotFoundException e) when (typeName == "CefSharp.WinForms.ChromiumWebBrowserDesigner" && e.FileName?.StartsWith("Microsoft.DotNet.DesignTools.Server,") == true)
        {
            output.Add(new { file, type = typeName, status = "load failure", error = e.Message });
            continue;
        }
        if (t.IsEnum)
        {
            foreach (var name in Enum.GetNames(t))
            {
                var value = Enum.Parse(t, name);
                string encoded = JsonSerializer.Serialize(value, t);
                if (!value.Equals(JsonSerializer.Deserialize(encoded, t))) { throw new InvalidDataException(name); }
                output.Add(new { file, type = t.FullName, field = name, encoded, status = "enum" });
            }
            continue;
        }
        foreach (var field in t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (!field.IsLiteral || !(field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly)) continue;
            constants.Add(new { file, type = typeName, name = field.Name, value = field.GetRawConstantValue() });
        }
        if (t.IsAbstract || !t.IsClass) { continue; }
        bool dataContract = t.IsDefined(typeof(DataContractAttribute), false);
        if (!dataContract && !typeName.StartsWith("CefSharp.DevTools.")) { continue; }
        var sample = Sample(t, dataContract, 2);
        int nonNull = sample.Count(pair => pair.Value != null);
        if (sample.Count == 0) { continue; }
        try
        {
            var serializer = new DataContractJsonSerializer(t);
            object Deserialize(JsonNode node)
            {
                if (!dataContract) { return node.Deserialize(t)!; }
                using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(node));
                return serializer.ReadObject(stream)!;
            }

            JsonNode Serialize(object instance)
            {
                if (!dataContract) { return JsonSerializer.SerializeToNode(instance, t)!; }
                using var result = new MemoryStream();
                serializer.WriteObject(result, instance);
                return JsonNode.Parse(result.ToArray())!;
            }
            string? constructor = null;
            if (t.GetConstructor(Type.EmptyTypes) is ConstructorInfo factory)
            {
                var left = factory.Invoke(null);
                var right = factory.Invoke(null);
                if (ReferenceEquals(left, right) || left.GetType() != t || right.GetType() != t ||
                    !JsonNode.DeepEquals(Serialize(left), Serialize(right)))
                    throw new InvalidDataException(typeName + " default construction");
                constructor = $"0x{factory.MetadataToken:x8}";
            }
            var model = Deserialize(sample);
            var first = Serialize(model);
            bool stable = JsonNode.DeepEquals(first, Serialize(Deserialize(first)));
            var properties = new List<object>();
            foreach (var property in t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var data = property.GetCustomAttribute<DataMemberAttribute>();
                var json = property.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>();
                if ((dataContract ? data == null : json == null) || property.GetMethod?.IsPublic != true) { continue; }
                string key = json?.Name ?? data?.Name ?? property.Name;
                if (sample[key] == null || !JsonNode.DeepEquals(sample[key], first[key])) { continue; }
                var value = property.GetValue(model);
                if (value == null) { throw new InvalidDataException(typeName + "." + property.Name); }
                var getter = $"0x{property.GetMethod.MetadataToken:x8}";
                string? setter = null;
                if (property.SetMethod?.IsPublic == true)
                {
                    var blank = property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null;
                    if (Equals(blank, value) && property.PropertyType.IsEnum)
                        blank = Enum.GetValues(property.PropertyType).Cast<object>().FirstOrDefault(candidate => !Equals(candidate, value)) ?? blank;
                    if (Equals(blank, value))
                    {
                        // A one-value enum admits no different named value. Exercise its numeric wire representation.
                        if (!property.PropertyType.IsEnum) { throw new InvalidDataException(key + " has no alternate value"); }
                        blank = Enum.ToObject(property.PropertyType, 1);
                    }
                    property.SetValue(model, blank);
                    if (Equals(blank, value) || !Equals(blank, property.GetValue(model)))
                        throw new InvalidDataException(key + " reset");
                    property.SetValue(model, value);
                    if (!Equals(value, property.GetValue(model)) || !JsonNode.DeepEquals(first, Serialize(model)))
                        throw new InvalidDataException(key + " restore");
                    setter = $"0x{property.SetMethod.MetadataToken:x8}";
                }
                properties.Add(new { name = property.Name, key, getter, setter });
            }
            bool match = sample.All(pair => first.AsObject().ContainsKey(pair.Key) && JsonNode.DeepEquals(pair.Value, first[pair.Key]));
            output.Add(new { file, type = t.FullName, sample, properties, constructor, nonNull, status = stable && match && nonNull > 0 ? "sample" : "review", first });
        }
        catch (Exception error)
        {
            output.Add(new { file, type = t.FullName, sample, status = "review", error = error.GetBaseException().Message });
        }
    }
}
File.WriteAllText(Path.Combine(args[1], "constants.json"), JsonSerializer.Serialize(constants));
File.WriteAllText(Path.Combine(args[1], "roundtrip.json"), JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));

static JsonObject Sample(Type t, bool dataContract, int depth)
{
    var sample = new JsonObject();

    foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
    {
        var a = p.GetCustomAttribute<DataMemberAttribute>();
        var json = p.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>();
        if (dataContract ? a == null : json == null) { continue; }
        Type type = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
        string key = json?.Name ?? a?.Name ?? p.Name;
        JsonNode? item = type == typeof(string) ? JsonValue.Create("test-测试") :
            type == typeof(bool) ? JsonValue.Create(true) :
            type == typeof(double) || type == typeof(float) ? JsonValue.Create(12.25) :
            type == typeof(int) || type == typeof(long) || type == typeof(uint) ? JsonValue.Create(7) :
            type.IsArray || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IList<>) ? new JsonArray() : null;
        if (type.IsEnum) { item = JsonSerializer.SerializeToNode(Enum.GetValues(type).GetValue(0), type); }
        if (type == typeof(byte[])) { item = JsonValue.Create("AAEC/w=="); }
        if (!dataContract && type == typeof(object)) { item = JsonValue.Create("payload"); }
        if (!dataContract && depth > 0 && type.IsClass && type.FullName!.StartsWith("CefSharp.DevTools."))
        {
            var child = Sample(type, false, depth - 1);
            if (child.Count > 0) { item = child; }
        }
        if (!dataContract && key == "headers" && item == null) { item = new JsonObject { ["X-Sample"] = "test" }; }
        sample[key] = item;

    }
    return sample;
}
