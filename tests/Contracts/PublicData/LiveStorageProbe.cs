#if LIVE_PROTOCOL
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.DevTools;
using CefSharp.DevTools.IndexedDB;
using CefSharp.DevTools.Network;
using CefSharp.OffScreen;

internal static class LiveStorageProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        string profile = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N"));
        using var settings = new CefSettings { RootCachePath = profile, CachePath = Path.Combine(profile, "Default") };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        try { File.WriteAllText(output, JsonSerializer.Serialize(Observe().GetAwaiter().GetResult())); }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
    }

    private static async Task Serve(TcpListener socket, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            using var client = await socket.AcceptTcpClientAsync(cancel);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? request = await reader.ReadLineAsync(cancel);
            if (request == null) continue;
            int contentLength = 0;
            string? header;
            while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync(cancel)))
            {
                const string key = "Content-Length: ";
                if (header.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(header.AsSpan(key.Length), System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            if (contentLength > 0)
            {
                var body = new char[contentLength];
                await reader.ReadBlockAsync(body, cancel);
            }
            bool payload = request.StartsWith("POST /payload ", StringComparison.Ordinal);
            string content = payload ? "fixture-response" : "<!doctype html><title>Storage</title><main>fixture</main>";
            string type = payload ? "text/plain" : "text/html";
            string reply = $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n{content}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancel);
        }
    }

    private static async Task<List<object>> Observe()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var cancel = new CancellationTokenSource();
        var responding = Serve(server, cancel.Token);
        string origin = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        try { return await Browse(origin); }
        finally
        {
            cancel.Cancel();
            try { await responding.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    private static async Task<List<object>> Browse(string origin)
    {
        const string database = "cefsharp-fixture";
        const string store = "records";
        const string cache = "cefsharp-cache";
        using var view = new ChromiumWebBrowser(origin + "/");
        if (!(await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success) throw new InvalidDataException("Storage page");
        var browser = view.GetBrowser();
        using var tools = browser.GetDevToolsClient();
        await tools.Network.EnableAsync().WaitAsync(Timeout);
        await tools.DOMStorage.EnableAsync().WaitAsync(Timeout);
        await tools.IndexedDB.EnableAsync().WaitAsync(Timeout);
        using var probe = new LiveProtocolProbe();
        using var registration = await Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().AddDevToolsMessageObserver(probe)).WaitAsync(Timeout);
        var records = new List<object>();
        var identifiers = new HashSet<int>();
        async Task<JsonElement> Send(object domain, string operation, params object?[] args)
        {
            var owner = domain.GetType();
            string query = owner.FullName!.Split('.')[^2] + "." + operation;
            var method = owner.GetMethod(operation + "Async") ?? throw new MissingMethodException(owner.FullName, operation);
            var inputs = method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray();
            var dispatched = (Task)method.Invoke(domain, inputs)!;
            object? model = null;
            string? decoding = null;
            try
            {
                await dispatched.WaitAsync(Timeout);
                model = dispatched.GetType().GetProperty("Result")!.GetValue(dispatched);
            }
            catch (JsonException ex) when (query == "DOMStorage.GetDOMStorageItems" && ex.Path == "$.entries[0]")
            {
                decoding = ex.Path;
            }
            var raw = await probe.NextReplyAsync();
            if (raw.Browser != browser.Identifier || raw.Id <= 0 || !identifiers.Add(raw.Id) || !raw.Success || model == null && decoding == null ||
                model is DevToolsMethodResponse outcome && (!outcome.Success || outcome.MessageId != raw.Id))
                throw new InvalidDataException(query + " " + raw.Json);
            using var json = JsonDocument.Parse(raw.Json);
            records.Add(new
            {
                type = owner.FullName, method.Name, token = $"0x{method.MetadataToken:x8}",
                query, raw.Browser, raw.Id, raw.Success, decoding, model = model?.GetType().FullName, raw.Json
            });
            return json.RootElement.Clone();
        }
        async Task ExpectScript(string script, object expected)
        {
            var result = await view.EvaluateScriptAsPromiseAsync(script).WaitAsync(Timeout);
            if (!result.Success || !Equals(result.Result, expected)) throw new InvalidDataException($"Expected {expected}, observed {result.Result}: {result.Message}");
        }
        void Require(bool condition, string name)
        {
            if (!condition) throw new InvalidDataException(name);
        }

        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        tools.Network.RequestWillBeSent += (_, args) =>
        {
            if (args.Request.Method == "POST" && args.Request.Url == origin + "/payload") pending.TrySetResult(args.RequestId);
        };
        await ExpectScript("return await (await fetch('/payload', {method:'POST',body:'fixture-request'})).text();", "fixture-response");
        string requestId = await pending.Task.WaitAsync(Timeout);
        var post = await Send(tools.Network, "GetRequestPostData", requestId);
        Require(post.GetProperty("postData").GetString() == "fixture-request", "POST body");
        var body = await Send(tools.Network, "GetResponseBody", requestId);
        Require(body.GetProperty("body").GetString() == "fixture-response" && !body.GetProperty("base64Encoded").GetBoolean(), "Response body");
        var search = await Send(tools.Network, "SearchInResponseBody", requestId, "fixture-response");
        Require(search.GetProperty("result")[0].GetProperty("lineContent").GetString() == "fixture-response", "Response search");

        var cookie = await Send(tools.Network, "SetCookie", "one", "value", origin + "/");
        Require(cookie.GetProperty("success").GetBoolean(), "Set cookie");
        await Send(tools.Network, "SetCookies", new List<CookieParam> { new() { Name = "two", Value = "batch", Url = origin + "/" } });
        await Send(tools.Storage, "SetCookies", new List<CookieParam> { new() { Name = "three", Value = "storage", Url = origin + "/" } });
        await ExpectScript("return document.cookie.split('; ').sort().join('|');", "one=value|three=storage|two=batch");
        await Send(tools.Network, "DeleteCookies", "one", origin + "/");
        await ExpectScript("return document.cookie.split('; ').sort().join('|');", "three=storage|two=batch");

        var local = new CefSharp.DevTools.DOMStorage.StorageId { SecurityOrigin = origin, IsLocalStorage = true };
        await Send(tools.DOMStorage, "SetDOMStorageItem", local, "flag", "fixture");
        var entries = await Send(tools.DOMStorage, "GetDOMStorageItems", local);
        Require(entries.GetProperty("entries")[0][0].GetString() == "flag" && entries.GetProperty("entries")[0][1].GetString() == "fixture", "DOM storage entries");
        await Send(tools.DOMStorage, "RemoveDOMStorageItem", local, "flag");
        await ExpectScript("return localStorage.length;", 0);
        await ExpectScript("localStorage.setItem('cleanup', 'second'); return localStorage.length;", 1);
        await Send(tools.DOMStorage, "Clear", local);
        await ExpectScript("return localStorage.length;", 0);

        await ExpectScript("""
            const opened = indexedDB.open('cefsharp-fixture', 1);
            opened.onupgradeneeded = () => opened.result.createObjectStore('records');
            const database = await new Promise((resolve, reject) => {
                opened.onsuccess = () => resolve(opened.result);
                opened.onerror = () => reject(opened.error);
            });
            const transaction = database.transaction('records', 'readwrite');
            transaction.objectStore('records').put('alpha', 'key-one');
            transaction.objectStore('records').put('beta', 'key-two');
            await new Promise((resolve, reject) => {
                transaction.oncomplete = resolve;
                transaction.onerror = () => reject(transaction.error);
            });
            database.close();
            return true;
            """, true);
        var databases = await Send(tools.IndexedDB, "RequestDatabaseNames", origin);
        Require(databases.GetProperty("databaseNames")[0].GetString() == database, "Database names");
        var schema = await Send(tools.IndexedDB, "RequestDatabase", database, origin);
        Require(schema.GetProperty("databaseWithObjectStores").GetProperty("objectStores")[0].GetProperty("name").GetString() == store, "Object store schema");
        var metadata = await Send(tools.IndexedDB, "GetMetadata", database, store, origin);
        Require(metadata.GetProperty("entriesCount").GetInt32() == 2, "IndexedDB count");
        var documents = await Send(tools.IndexedDB, "RequestData", database, store, 0, 10, origin);
        Require(documents.GetProperty("objectStoreDataEntries").GetArrayLength() == 2, "IndexedDB documents");
        var key = new Key { Type = CefSharp.DevTools.IndexedDB.KeyType.String, String = "key-one" };
        await Send(tools.IndexedDB, "DeleteObjectStoreEntries", database, store,
            new KeyRange { Lower = key, Upper = key, LowerOpen = false, UpperOpen = false }, origin);
        await ExpectScript("""
            const opened = indexedDB.open('cefsharp-fixture');
            const database = await new Promise(resolve => opened.onsuccess = () => resolve(opened.result));
            const keys = database.transaction('records').objectStore('records').getAllKeys();
            const result = await new Promise(resolve => keys.onsuccess = () => resolve(keys.result.join(',')));
            database.close();
            return result;
            """, "key-two");
        await Send(tools.IndexedDB, "ClearObjectStore", database, store, origin);
        await Send(tools.IndexedDB, "DeleteDatabase", database, origin);
        await ExpectScript("return (await indexedDB.databases()).length;", 0);

        await ExpectScript("await caches.open('cefsharp-cache'); return true;", true);
        var caches = await Send(tools.CacheStorage, "RequestCacheNames", origin);
        var descriptor = caches.GetProperty("caches")[0];
        Require(descriptor.GetProperty("cacheName").GetString() == cache, "Cache name");
        string cacheId = descriptor.GetProperty("cacheId").GetString()!;
        var cached = await Send(tools.CacheStorage, "RequestEntries", cacheId, 0, 10);
        Require(cached.GetProperty("cacheDataEntries").GetArrayLength() == 0, "Empty cache");
        await Send(tools.CacheStorage, "DeleteCache", cacheId);
        await ExpectScript("return (await caches.keys()).length;", 0);
        await Send(tools.Storage, "ClearDataForOrigin", origin, "cookies");
        await ExpectScript("return document.cookie;", "");
        return records;
    }
}
#endif
