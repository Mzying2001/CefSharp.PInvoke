using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

internal static class WireProbe
{
    public static void Run(string directory, string samples, string output)
    {
        var assemblies = new[] { "CefSharp", "CefSharp.Core" }.ToDictionary(name => name,
            name => Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, name + ".dll"))));
        var records = new List<object>();
        var seen = new HashSet<Type>();
        foreach (var row in JsonNode.Parse(File.ReadAllBytes(samples))!.AsArray())
        {
            if ((string?)row!["status"] != "sample") continue;
            var type = assemblies[(string)row["file"]!].GetType((string)row["type"]!, true)!;
            if (!seen.Add(type)) throw new InvalidDataException(type.FullName);
            var contract = type.IsDefined(typeof(DataContractAttribute), false)
                ? new DataContractJsonSerializer(type) : null;

            JsonNode? RoundTrip(string input)
            {
                if (contract == null)
                    return JsonSerializer.SerializeToNode(JsonSerializer.Deserialize(input, type), type);
                using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(input));
                using var target = new MemoryStream();
                contract.WriteObject(target, contract.ReadObject(source));
                return JsonNode.Parse(target.ToArray());
            }

            void Observe(string test, string input, JsonNode? expected = null, string? boundary = null)
            {
                JsonNode? result;
                try
                {
                    result = RoundTrip(input);
                }
                catch (Exception e) when (e is JsonException or SerializationException)
                {
                    if (expected != null || boundary != null) throw;
                    records.Add(new { type = type.FullName, test, input, error = e.GetType().FullName });
                    return;
                }
                if (test == "malformed" || expected != null && !JsonNode.DeepEquals(expected, result) ||
                    !JsonNode.DeepEquals(result, RoundTrip(result?.ToJsonString() ?? "null")))
                    throw new InvalidDataException(type.FullName + " " + test);
                if (boundary != null)
                {
                    var sent = JsonNode.Parse(input)![boundary]!;
                    var received = result?[boundary];
                    // Untyped DataContract members deserialize an object as System.Object and drop its fields.
                    if (contract != null && sent is JsonObject && (type.FullName, boundary) is
                        ("CefSharp.JavascriptResponse", "Result") or ("CefSharp.Internals.JavascriptProperty", "PropertyValue"))
                        sent = new JsonObject();
                    if (!Contains(sent, received)) throw new InvalidDataException(type.FullName + "." + boundary);
                }
                records.Add(new { type = type.FullName, test, input, result });
            }

            var sample = row["sample"]!.AsObject();
            Observe("baseline", sample.ToJsonString(), row["first"]!);
            Observe("empty", "{}");
            Observe("malformed", "{\"incomplete\":");
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                var key = contract == null ? property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                    : property.GetCustomAttribute<DataMemberAttribute>() is { } member ? member.Name ?? property.Name : null;
                if (key == null) continue;
                if (!sample.ContainsKey(key)) throw new InvalidDataException(type.FullName + "." + key);
                var copy = sample.DeepClone().AsObject();
                copy[key] = null;
                Observe(key + "/null", copy.ToJsonString());
                var field = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                foreach (var value in Values(field))
                {
                    copy[key] = value;
                    Observe(key + "/boundary", copy.ToJsonString(), boundary: key);
                }
            }
        }
        if (records.Count != 9198) throw new InvalidDataException($"Expected 9198 observations, found {records.Count}");
        if (seen.Count != 838) throw new InvalidDataException($"Expected 838 models, found {seen.Count}");
        File.WriteAllText(output, JsonSerializer.Serialize(records));
        Console.WriteLine($"{seen.Count} models, {records.Count} wire observations");
    }

    // Deserialization can add defaults to nested objects. Every supplied field must survive.
    private static bool Contains(JsonNode? sent, JsonNode? received) => (sent, received) switch
    {
        (JsonObject a, JsonObject b) => a.All(p => b.ContainsKey(p.Key) && Contains(p.Value, b[p.Key])),
        (JsonArray a, JsonArray b) => a.Count == b.Count && a.Zip(b).All(pair => Contains(pair.First, pair.Second)),
        _ => JsonNode.DeepEquals(sent, received)
    };

    private static IEnumerable<JsonNode> Values(Type type)
    {
        if (type == typeof(string)) return ["", "测试\0\u2028😀"];
        if (type == typeof(bool)) return [false];
        if (type == typeof(int)) return [int.MinValue, int.MaxValue];
        if (type == typeof(long)) return [long.MinValue, long.MaxValue];
        if (type == typeof(uint)) return [0, uint.MaxValue];
        if (type == typeof(double)) return [double.MinValue, double.MaxValue];
        if (type == typeof(float)) return [float.MinValue, float.MaxValue];
        if (type.IsEnum) return [JsonSerializer.SerializeToNode(Enum.GetValues(type).GetValue(Enum.GetValues(type).Length - 1), type)!];
        if (type == typeof(byte[])) return ["", "////"];
        if (type.IsArray || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IList<>))
        {
            var element = type.GetElementType() ?? type.GetGenericArguments()[0];
            var item = Values(element).FirstOrDefault() ?? new JsonObject();
            return [new JsonArray(item, item.DeepClone())];
        }
        if (type == typeof(object)) return [new JsonObject { ["items"] = new JsonArray(1, true, "测试") }];
        return [];
    }
}
