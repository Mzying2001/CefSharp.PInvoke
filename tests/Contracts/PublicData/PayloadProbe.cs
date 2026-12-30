using System.Collections;
using System.Collections.Specialized;
using System.Reflection;
using System.Text;

internal static class PayloadProbe
{
    public static void Verify(List<object> records)
    {
        Type Load(string library, string name) =>
            Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, library + ".dll")).GetType(name, true)!;
        Type Resolve(string name) => Load("CefSharp.Core.Runtime", "CefSharp.Core." + name);
        object? Call(object target, string name, params object?[] args)
        {
            var type = target as Type ?? target.GetType();
            MethodBase method = name == ".ctor" ? type.GetConstructor(Type.EmptyTypes)! :
                type.GetMethods().Single(m => m.Name == name && m.GetParameters().Length == args.Length);
            var value = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target is Type ? null : target, args);
            records.Add(new
            {
                type = method.DeclaringType!.FullName, method.Name, arity = args.Length,
                result = value is string or bool or ulong or long or Enum ? value.ToString() : null
            });
            return value;
        }
        object? Get(object obj, string name) => Call(obj, "get_" + name);
        void Check(object obj, string name, object? expected)
        {
            var actual = Get(obj, name);
            if (!Equals(actual, expected)) throw new InvalidDataException($"{obj.GetType()}.{name}: {actual} != {expected}");
        }
        void Change(object obj, string name, object value)
        {
            Call(obj, "set_" + name, value);
            Check(obj, name, value);
        }

        const string url = "https://example.invalid/";
        const string file = @"C:\fixture\文件.txt";
        using var drag = (IDisposable)Call(Resolve("DragData"), "Create")!;
        Check(drag, "HasImage", false);
        Check(drag, "Image", null);
        var hotspot = Get(drag, "ImageHotspot")!;
        if (!Equals(hotspot, Activator.CreateInstance(hotspot.GetType()))) throw new InvalidDataException("Image hotspot");
        foreach (var name in new[] { "IsFile", "IsLink", "IsReadOnly", "IsFragment" })
        {
            var original = (bool)Get(drag, name)!;
            Change(drag, name, !original);
            Change(drag, name, original);
        }
        Change(drag, "FileName", "example.txt");
        Change(drag, "LinkUrl", url);
        Change(drag, "LinkTitle", "标题");
        Call(drag, "set_LinkMetaData", "meta");
        Check(drag, "LinkMetaData", "");
        Change(drag, "LinkMetaData", "text/plain:example.txt:" + url);
        Change(drag, "FragmentBaseUrl", url);
        Change(drag, "FragmentHtml", "<p>text</p>");
        Change(drag, "FragmentText", "original");
        using var clone = (IDisposable)Call(drag, "Clone")!;
        Change(drag, "FragmentText", "new");
        Check(clone, "FragmentText", "original");
        Check(clone, "LinkUrl", url);
        Call(drag, "AddFile", file, "文件.txt");
        if (((IEnumerable)Get(drag, "FilePaths")!).Cast<string>().Single() != file ||
            ((IEnumerable)Get(drag, "FileNames")!).Cast<string>().Single() != "文件.txt")
            throw new InvalidDataException("Dragged files");
        Call(drag, "ClearFilenames");
        if (((IEnumerable)Get(drag, "FilePaths")!).Cast<string>().Any()) throw new InvalidDataException("Clear files");
        Call(drag, "ResetFileContents");
        using var sink = new MemoryStream();
        if (Convert.ToInt64(Call(drag, "GetFileContents", sink)) != 0 || sink.Length != 0)
            throw new InvalidDataException("File contents");

        using var request = (IDisposable)Call(Resolve("Request"), ".ctor")!;
        using var post = (IDisposable)Call(Resolve("PostData"), ".ctor")!;
        using var element = (IDisposable)Call(Resolve("PostDataElement"), ".ctor")!;
        foreach (var value in new[] { request, post, element })
        {
            Check(value, "IsReadOnly", false);
            if (!ReferenceEquals(Call(value, "UnWrap"), value)) throw new InvalidDataException("Unwrap");
        }
        Check(request, "Identifier", 0UL);
        foreach (var name in new[] { "ResourceType", "TransitionType" })
        {
            var value = Get(request, name)!;
            if (!Enum.IsDefined(value.GetType(), value)) throw new InvalidDataException(name);
        }
        Change(request, "Url", url);
        Change(request, "Method", "POST");
        Change(request, "Flags", Enum.ToObject(Get(request, "Flags")!.GetType(), 1));
        var policy = Get(request, "ReferrerPolicy")!;
        Call(request, "SetReferrer", url, policy);
        Check(request, "ReferrerUrl", url);
        Check(request, "ReferrerPolicy", policy);
        Call(request, "set_Headers", new NameValueCollection { ["X-Test"] = "one", ["Content-Type"] = "text/plain; charset=utf-8" });
        Call(request, "SetHeaderByName", "X-Test", "two", false);
        if (!Equals(Call(request, "GetHeaderByName", "X-Test"), "one")) throw new InvalidDataException("Overwrite");
        Call(request, "SetHeaderByName", "X-Test", "two", true);
        if (((NameValueCollection)Get(request, "Headers")!)["X-Test"] != "two") throw new InvalidDataException("Headers");
        Call(request, "InitializePostData");
        using var cached = (IDisposable?)Get(request, "PostData") ?? throw new InvalidDataException("Initialization");
        Check(post, "HasExcludedElements", false);
        Change(element, "File", file);
        Call(element, "SetToEmpty");
        if (Get(element, "Type")!.ToString() != "Empty") throw new InvalidDataException("Empty");
        var bytes = Encoding.UTF8.GetBytes("测试");
        Call(element, "set_Bytes", bytes);
        if (!bytes.SequenceEqual((byte[])Get(element, "Bytes")!)) throw new InvalidDataException("Bytes");
        if (!Equals(Call(post, "AddElement", element), true) || !Equals(Call(post, "RemoveElement", element), true))
            throw new InvalidDataException("Element membership");
        using var other = (IDisposable)Call(post, "CreatePostDataElement")!;
        Check(other, "IsReadOnly", false);
        var extensions = Load("CefSharp", "CefSharp.PostDataExtensions");
        Call(extensions, "AddData", post, bytes);
        Call(extensions, "AddData", post, "测试", Encoding.UTF8);
        Call(extensions, "AddFile", post, file);
        Call(request, "set_PostData", post);
        if (!ReferenceEquals(cached, Get(request, "PostData"))) throw new InvalidDataException("Cached body");
        using var fresh = (IDisposable)Call(Resolve("Request"), ".ctor")!;
        Call(fresh, "set_PostData", post);
        using var body = (IDisposable)Get(fresh, "PostData")!;
        var items = ((IEnumerable)Get(body, "Elements")!).Cast<IDisposable>().ToArray();
        if (items.Length != 3 || !Equals(Call(extensions, "GetCharSet", request), "utf-8"))
            throw new InvalidDataException("Upload");
        foreach (var item in items.Take(2))
            if (!Equals(Call(extensions, "GetBody", item, "utf-8"), "测试")) throw new InvalidDataException("Text");
        Check(items[2], "File", file);
        foreach (var item in items) item.Dispose();
        Call(post, "RemoveElements");
        if (((IEnumerable)Get(post, "Elements")!).Cast<object>().Count() != 3) throw new InvalidDataException("Cached elements");
        using var cleared = (IDisposable)Call(Resolve("Request"), ".ctor")!;
        Call(cleared, "set_PostData", post);
        using var empty = (IDisposable)Get(cleared, "PostData")!;
        if (((IEnumerable)Get(empty, "Elements")!).Cast<object>().Any())
            throw new InvalidDataException("Native body still has elements");
    }
}
