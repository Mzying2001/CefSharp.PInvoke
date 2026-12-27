using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class EventStreamProbe
{
    public static void Run(string directory, string samples, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.Core.dll")));
        var type = assembly.GetType("CefSharp.DevTools.DevToolsClient", true)!;
        var observer = type.GetInterfaces().Single(i => i.Name == "IDevToolsMessageObserver").GetMethod("OnDevToolsEvent")!;
        var data = JsonNode.Parse(File.ReadAllBytes(samples))!.AsArray()
            .Where(x => (string?)x!["status"] == "sample").ToDictionary(x => (string)x!["type"]!);
        var protocol = Path.Combine(Path.GetDirectoryName(samples)!, "protocol.json");
        var common = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var converters = new JsonSerializerOptions();
        converters.Converters.Add((System.Text.Json.Serialization.JsonConverter)Activator.CreateInstance(
            common.GetType("CefSharp.Internals.Json.JsonEnumConverterFactory", true)!)!);
        var records = new List<object>();
        var seen = new HashSet<string>();
        foreach (var entry in JsonNode.Parse(File.ReadAllBytes(protocol))!.AsArray())
        {
            if ((string?)entry!["eventName"] is not string name) continue;
            var command = (string)entry["command"]!;
            if (!seen.Add(command)) throw new InvalidDataException(command);
            using var client = (IDisposable)type.GetConstructors().Single().Invoke([null]);
            type.GetProperty("CaptureSyncContext")!.SetValue(client, false);
            var owner = assembly.GetType((string)entry["type"]!, true)!;
            var domain = Activator.CreateInstance(owner, client);
            var evt = owner.GetEvent(name)!;
            var signature = evt.EventHandlerType!;
            var argument = signature.GetGenericArguments().Single();
            var sample = data.GetValueOrDefault(argument.FullName!);
            if (sample == null && argument != typeof(EventArgs)) throw new InvalidDataException(argument.FullName);
            var model = JsonSerializer.Deserialize(sample?["sample"]?.ToJsonString() ?? "{}", argument);
            var json = JsonSerializer.Serialize(model, argument, converters);
            var errors = new List<Exception>();
            var errorEvent = type.GetEvent("DevToolsEventError")!;
            EventHandler<object> error = (_, args) => errors.Add((Exception)args.GetType().GetProperty("Exception")!.GetValue(args)!);
            errorEvent.AddEventHandler(client, error.Method.CreateDelegate(errorEvent.EventHandlerType!, error.Target));
            var received = new List<object>();
            EventHandler<object> capture = (_, value) => received.Add(value);
            var listener = capture.Method.CreateDelegate(signature, capture.Target);
            void Send()
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                observer.Invoke(client, [null, command, stream]);
            }
            evt.AddEventHandler(domain, listener);
            Send();
            if (errors.Count > 0) throw new InvalidDataException(command, errors[0]);
            if (received.Count != 1 || received[0].GetType() != argument) throw new InvalidDataException(command);
            var actual = JsonSerializer.SerializeToNode(received[0], argument);
            if (sample != null && !JsonNode.DeepEquals(actual, sample["first"])) throw new InvalidDataException(command + " content");
            evt.RemoveEventHandler(domain, listener);
            Send();
            if (received.Count != 1 || errors.Count != 0) throw new InvalidDataException(command + " removal");
            var add = $"0x{evt.AddMethod!.MetadataToken:x8}";
            var remove = $"0x{evt.RemoveMethod!.MetadataToken:x8}";
            if (add != (string)entry["add"]! || remove != (string)entry["remove"]!) throw new InvalidDataException(command + " token");
            records.Add(new { type = owner.FullName, name, command, add, remove, argument = argument.FullName, json, actual });
        }
        if (records.Count != 224) throw new InvalidDataException("Event count");
        File.WriteAllText(output, JsonSerializer.Serialize(records));
    }
}
