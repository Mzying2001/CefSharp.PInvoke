using System.Collections.Specialized;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

internal static class ResourceProbe
{
    public static void Run(string directory, string output)
    {
        var assembly = Assembly.LoadFrom(Path.GetFullPath(Path.Combine(directory, "CefSharp.dll")));
        var calls = new List<object>();
        Type Resolve(string name) => assembly.GetType("CefSharp." + name, true)!;
        var handler = Resolve("ResourceHandler");
        object? Invoke(MethodBase method, object? target, params object?[] args)
        {
            var result = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target, args);
            calls.Add(new { type = method.DeclaringType!.FullName, method.Name, id = $"CefSharp/0x{method.MetadataToken:x8}" });
            return result;
        }
        object Factory(string name, params object?[] args) =>
            Invoke(handler.GetMethods().Single(m => m.Name == name && m.GetParameters().Length == args.Length), null, args)!;
        object? Get(object obj, string name) => Invoke(obj.GetType().GetProperty(name)!.GetMethod!, obj);
        void Check(object obj, string name, object? expected)
        {
            if (!Equals(Get(obj, name), expected)) throw new InvalidDataException(obj.GetType() + "." + name);
        }
        void Change(object obj, string name, object? value)
        {
            Invoke(obj.GetType().GetProperty(name)!.SetMethod!, obj, value);
            Check(obj, name, value);
        }

        const string mime = "text/plain";
        foreach (var type in new[] { handler, Resolve("Lagacy.ResourceHandler") })
        foreach (bool owned in new[] { true, false })
        {
            using var original = new MemoryStream();
            using var replacement = new MemoryStream();
            var obj = Invoke(type.GetConstructors().Single(), null, mime, original, !owned, "utf-8")!;
            Check(obj, "MimeType", mime);
            Check(obj, "Stream", original);
            Check(obj, "AutoDisposeStream", !owned);
            Check(obj, "Charset", "utf-8");
            Check(obj, "StatusCode", 200);
            Check(obj, "StatusText", "OK");
            Check(obj, "ResponseLength", null);
            Check(obj, "ErrorCode", null);
            var headers = (NameValueCollection)Get(obj, "Headers")!;
            if (headers["Access-Control-Allow-Origin"] != (type == handler ? "*" : null))
                throw new InvalidDataException("Default origin");
            headers["X-Test"] = "one";
            if (((NameValueCollection)Get(obj, "Headers")!)["x-test"] != "one")
                throw new InvalidDataException("Header lookup");
            Change(obj, "MimeType", "text/html");
            Change(obj, "Charset", "utf-16");
            Change(obj, "Stream", replacement);
            Change(obj, "StatusCode", 404);
            Change(obj, "StatusText", "Missing");
            Change(obj, "ResponseLength", 1L << 34);
            Change(obj, "ResponseLength", null);
            Change(obj, "ErrorCode", Enum.Parse(Resolve("CefErrorCode"), "Aborted"));
            Change(obj, "ErrorCode", null);
            Change(obj, "AutoDisposeStream", owned);
            var dispose = type.GetMethod("Dispose", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            Invoke(dispose, obj);
            if (replacement.CanRead == owned) throw new InvalidDataException("Stream ownership");
        }

        void Bytes(object obj, byte[] expected)
        {
            Check(obj, "MimeType", mime);
            if (!((byte[])Get(obj, "Data")!).SequenceEqual(expected)) throw new InvalidDataException("Payload");
        }
        try
        {
            Factory("FromByteArray", Array.Empty<byte>(), mime, "utf-8");
            throw new InvalidDataException("Accepted empty payload");
        }
        catch (TargetInvocationException ex) when (ex.InnerException?.Message == "Unable to load byte[] with length 0.")
        {
            calls.Add(new { rejected = ex.InnerException.Message });
        }
        foreach (var text in new[] { "ASCII", "页面🌐" })
        {
            var encoding = Encoding.UTF8;
            var data = encoding.GetBytes(text);
            var array = Invoke(Resolve("ByteArrayResourceHandler").GetConstructors().Single(), null, mime, data)!;
            Bytes(array, data);
            Change(array, "MimeType", "text/html");
            Bytes(Factory("FromByteArray", data, mime, "utf-8"), data);
            Bytes(Factory("FromString", text, ".txt"), data);
            foreach (bool bom in new[] { true, false })
            {
                byte[] expected = bom ? [.. encoding.GetPreamble(), .. data] : data;
                Bytes(Factory("FromString", text, encoding, bom, mime), expected);
                using var memory = (MemoryStream)Factory("GetMemoryStream", text, encoding, bom);
                if (!memory.ToArray().SequenceEqual(expected) ||
                    !((byte[])Factory("GetByteArray", text, encoding, bom)).SequenceEqual(expected))
                    throw new InvalidDataException("Preamble");
            }
        }

        var file = Invoke(Resolve("FileResourceHandler").GetConstructors().Single(), null, mime, assembly.Location)!;
        Check(file, "FilePath", assembly.Location);
        using var opened = (IDisposable)Factory("FromFilePath", assembly.Location, mime, true);
        Check(opened, "MimeType", mime);
        if (((Stream)Get(opened, "Stream")!).ReadByte() != 'M') throw new InvalidDataException("File payload");
        Check(file, "MimeType", mime);
        Change(file, "MimeType", "text/html");
        if (!Equals(Factory("GetMimeType", ".html"), "text/html")) throw new InvalidDataException("MIME lookup");
        using var error = (IDisposable)Factory("ForErrorMessage", "missing", HttpStatusCode.NotFound);
        Check(error, "StatusCode", 404);
        using var input = new MemoryStream();
        using var stream = (IDisposable)Factory("FromStream", input, mime, false, "utf-8");
        Check(stream, "Stream", input);
        Check(stream, "AutoDisposeStream", false);
        File.WriteAllText(output, JsonSerializer.Serialize(calls));
    }
}
