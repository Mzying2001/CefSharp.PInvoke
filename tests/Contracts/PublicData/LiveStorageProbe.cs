#if LIVE_PROTOCOL
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CefSharp;
using CefSharp.DevTools;
using CefSharp.DevTools.Fetch;
using CefSharp.DevTools.IndexedDB;
using CefSharp.DevTools.Network;
using CefSharp.OffScreen;
using Auth = CefSharp.DevTools.WebAuthn;
using Fetch = CefSharp.DevTools.Fetch;

internal static class LiveStorageProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    internal const string AuthUser = "fixture-user";
    internal const string AuthPassword = "fixture-password";
    internal const string AuthRealm = "fixture-auth";

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        // Chromium creates additional subdirectories for persistent storage on Windows.
        string profile = Directory.CreateTempSubdirectory("cefsharp-storage-").FullName;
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
            string? intercepted = null;
            string? webSocketKey = null;
            bool authenticated = false;
            string? header;
            while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync(cancel)))
            {
                const string ws = "Sec-WebSocket-Key: ";
                if (header.StartsWith(ws, StringComparison.OrdinalIgnoreCase)) webSocketKey = header[ws.Length..];
                const string key = "Content-Length: ";
                if (header.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(header.AsSpan(key.Length), System.Globalization.CultureInfo.InvariantCulture);
                }
                const string fixture = "X-Intercepted: ";
                if (header.StartsWith(fixture, StringComparison.OrdinalIgnoreCase))
                    intercepted = header[fixture.Length..];
                const string authorization = "Authorization: Basic ";
                if (header.StartsWith(authorization, StringComparison.OrdinalIgnoreCase))
                    authenticated = header[authorization.Length..] ==
                        Convert.ToBase64String(Encoding.ASCII.GetBytes(AuthUser + ":" + AuthPassword));
            }
            if (contentLength > 0)
            {
                var body = new char[contentLength];
                await reader.ReadBlockAsync(body, cancel);
            }
            string path = request.Split(' ')[1];
            if (path == "/echo" && webSocketKey != null)
            {
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(webSocketKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
                    $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), cancel);
                using var ws = WebSocket.CreateFromStream(stream, true, null, Timeout);
                var buffer = new byte[128];
                var message = await ws.ReceiveAsync(buffer.AsMemory(), cancel);
                if (message.MessageType != WebSocketMessageType.Text || !message.EndOfMessage ||
                    Encoding.UTF8.GetString(buffer, 0, message.Count) != "fixture request")
                    throw new InvalidDataException("WebSocket request");
                await ws.SendAsync("fixture response"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, cancel);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "fixture complete", cancel);
                continue;
            }
            bool challenge = path == "/intercept-auth" && !authenticated;
            string? content = path switch
            {
                "/payload" => "fixture-response",
                "/intercept-continue" => intercepted ?? "missing-header",
                "/response-body" => "response fixture",
                "/response-stream" => "stream fixture",
                "/intercept-auth" => challenge ? "auth required" : "auth fixture",
                "/intercept-fulfill" or "/intercept-fail" => "unexpected transport",
                _ => null
            };
            string type;
            switch (path)
            {
                case "/.well-known/web-identity":
                    type = "application/json";
                    string provider = $"http://localhost:{((IPEndPoint)socket.LocalEndpoint).Port}/config.json";
                    content = JsonSerializer.Serialize(new { provider_urls = new[] { provider } });
                    break;
                case "/config.json":
                    type = "application/json";
                    content = """{"accounts_endpoint":"/accounts","client_metadata_endpoint":"/client","id_assertion_endpoint":"/assert","login_url":"/login"}""";
                    break;
                case "/accounts":
                    type = "application/json";
                    content = """{"accounts":[{"id":"test","name":"Local Test","email":"test@example.test","approved_clients":[]}]}""";
                    break;
                case "/client?client_id=test":
                    type = "application/json";
                    content = "{}";
                    break;
                case "/coverage.html":
                    type = "text/html";
                    content = "<title>Coverage</title><script>function covered(){return 11}window.value=covered();</script>";
                    break;
                case "/compile.js":
                    type = "application/javascript";
                    // Blink only produces a cache for external scripts of at least 1024 characters.
                    content = string.Concat(Enumerable.Range(0, 64).Select(i => $"function fixture{i}() {{ return {i}; }}\n"))
                        + "window.compiledFixture = fixture42();";
                    break;
                case "/worker.js":
                    type = "application/javascript";
                    content = """
                        async function notify(value) {
                            for (const client of await clients.matchAll({ includeUncontrolled: true })) client.postMessage(value);
                        }
                        self.onpush = e => e.waitUntil(notify('push:' + e.data.text()));
                        self.addEventListener('sync', e => e.waitUntil(notify('sync:' + e.tag + ':' + e.lastChance)));
                        self.addEventListener('periodicsync', e => e.waitUntil(notify('periodic:' + e.tag)));
                        self.onmessage = () => { throw new Error('fixture-worker-error'); };
                        """;
                    break;
                case "/navigation-fixture":
                    type = "text/html";
                    content = "<!doctype html><title>Navigation fixture</title><link rel=stylesheet href=/fixture.css><main>navigation fixture</main>";
                    break;
                case "/fixture.css":
                    type = "text/css";
                    content = "main { color: rgb(17, 34, 51); }\n";
                    break;
                case "/" + LiveProtocolEventProbe.AdImage:
                case "/cache.svg":
                    type = "image/svg+xml";
                    content = "<svg xmlns='http://www.w3.org/2000/svg' width='1' height='1'/>";
                    break;
                case "/truncated.sxg":
                    type = "application/signed-exchange;v=b3";
                    content = "sxg1-b3\0";
                    break;
                case "/event-stream-fixture":
                    type = "text/event-stream";
                    content = "id: 7\nevent: fixture\ndata: loopback event\n\n";
                    break;
                default:
                    type = content == null ? "text/html" : "text/plain";
                    content ??= "<!doctype html><title>Storage</title><main>fixture</main>";
                    break;
            }
            string status = challenge ? "401 Unauthorized" : "200 OK";
            string auth = challenge ? $"WWW-Authenticate: Basic realm=\"{AuthRealm}\"\r\n" : "";
            if (path == "/truncated.sxg") auth += "X-Content-Type-Options: nosniff\r\n";
            if (path == "/cache.svg") auth += "Cache-Control: public, max-age=3600\r\n";
            string reply = $"HTTP/1.1 {status}\r\n{auth}X-Fixture-Path: {path}\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n{content}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancel);
        }
    }

    private static Task<List<object>> Observe() => WithLoopback(Browse);

    internal static async Task<List<object>> WithLoopback(Func<string, Task<List<object>>> browse)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var cancel = new CancellationTokenSource();
        // A speculative connection can remain idle while another connection carries the navigation.
        var responding = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Serve(server, cancel.Token)));
        string origin = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";
        try { return await browse(origin); }
        finally
        {
            cancel.Cancel();
            try { await responding.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        }
    }

    internal static Auth.VirtualAuthenticatorOptions VirtualAuthenticator() => new()
    {
        Protocol = Auth.AuthenticatorProtocol.Ctap2,
        Transport = Auth.AuthenticatorTransport.Internal,
        HasResidentKey = true,
        HasUserVerification = true,
        IsUserVerified = true,
        AutomaticPresenceSimulation = true
    };

    internal static Auth.Credential FixtureCredential()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new Auth.Credential
        {
            CredentialId = Encoding.ASCII.GetBytes("fixture-credential"),
            UserHandle = Encoding.ASCII.GetBytes("fixture-user"),
            RpId = "localhost", IsResidentCredential = true,
            PrivateKey = key.ExportPkcs8PrivateKey(), SignCount = 1
        };
    }

    internal const string CreateCredential = """
        const result = await navigator.credentials.create({publicKey: {
            challenge: crypto.getRandomValues(new Uint8Array(32)),
            rp: {name: 'Fixture'},
            user: {id: new TextEncoder().encode('fixture-user'), name: 'fixture', displayName: 'Fixture'},
            pubKeyCredParams: [{type: 'public-key', alg: -7}],
            authenticatorSelection: {residentKey: 'required', userVerification: 'required'}, timeout: 5000
        }});
        window.fixtureId = result.rawId;
        return result.type;
        """;

    internal const string RegisterWorker = """
        window.workerMessages = [];
        navigator.serviceWorker.onmessage = e => workerMessages.push(e.data);
        const reg = await navigator.serviceWorker.register('/worker.js', { scope: '/worker/' });
        const worker = reg.installing || reg.waiting || reg.active;
        if (worker.state !== 'activated') await new Promise((resolve, reject) => {
            worker.onstatechange = () => {
                if (worker.state === 'activated') resolve();
                if (worker.state === 'redundant') reject(new Error('Worker redundant'));
            };
        });
        window.fixtureRegistration = reg;
        return reg.scope;
        """;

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
        Task<JsonElement> Send(object domain, string operation, params object?[] args) => Issue(domain, operation, true, args);
        async Task<JsonElement> Issue(object domain, string operation, bool record, params object?[] args)
        {
            var owner = domain.GetType();
            string query = owner.FullName!.Split('.')[^2] + "." + operation;
            var method = (operation == "LoadNetworkResource"
                ? owner.GetMethod(operation + "Async", args.Select(arg => arg!.GetType()).ToArray())
                : owner.GetMethod(operation + "Async")) ?? throw new MissingMethodException(owner.FullName, operation);
            var inputs = method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray();
            var dispatched = (Task)method.Invoke(domain, inputs)!;
            object? model = null;
            string? decoding = null;
            try
            {
                await dispatched.WaitAsync(Timeout);
                model = dispatched.GetType().GetProperty("Result")!.GetValue(dispatched);
            }
            catch (DevToolsClientException ex) when (query is "Memory.PrepareForLeakDetection" or "WebAuthn.AddCredential")
            {
                var rejected = await probe.NextReplyAsync();
                using var error = JsonDocument.Parse(rejected.Json);
                Require(!rejected.Success && rejected.Browser == browser.Identifier && rejected.Id == ex.Response.MessageId &&
                    identifiers.Add(rejected.Id) && error.RootElement.GetProperty("code").GetInt32() == ex.Response.Code &&
                    (query == "Memory.PrepareForLeakDetection"
                        ? ex.Response.Code == -32000 && error.RootElement.GetProperty("message").GetString() == "Failed to run leak detection"
                        : ex.Response.Code == -32602 && error.RootElement.GetProperty("data").GetString()!.Contains("params.credential.credentialId")),
                    query + " rejection");
                records.Add(new
                {
                    type = owner.FullName, method.Name, token = $"0x{method.MetadataToken:x8}",
                    query, rejected.Browser, rejected.Id, rejected.Success, decoding, model = (string?)null, rejected.Json
                });
                return error.RootElement.Clone();
            }
            catch (DevToolsClientException ex)
            {
                var rejected = await probe.NextReplyAsync();
                throw new InvalidDataException(query + " " + rejected.Json, ex);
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
            if (model is CefSharp.DevTools.Tracing.RequestMemoryDumpResponse dump)
                Require(dump.Success == json.RootElement.GetProperty("success").GetBoolean() &&
                    dump.DumpGuid == json.RootElement.GetProperty("dumpGuid").GetString(), "Typed memory dump");
            if (record) records.Add(new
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
        string frame = (await Issue(tools.Page, "GetFrameTree", false)).GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()!;

        string storageKey = (await Issue(tools.Storage, "GetStorageKey", false, frame)).GetProperty("storageKey").GetString()!;
        Require(storageKey == origin + "/", "Storage key");
        var options = new LoadNetworkResourceOptions { DisableCache = true, IncludeCredentials = false };
        foreach (bool frameFirst in new[] { false, true })
        {
            string url = origin + "/payload";
            var loaded = frameFirst
                ? await Send(tools.Network, "LoadNetworkResource", frame, url, options)
                : await Send(tools.Network, "LoadNetworkResource", url, options, frame);
            var resource = loaded.GetProperty("resource");
            Require(resource.GetProperty("success").GetBoolean() && resource.GetProperty("httpStatusCode").GetInt32() == 200,
                "Loopback network resource");
            string stream = resource.GetProperty("stream").GetString()!;
            try
            {
                var data = await Issue(tools.IO, "Read", false, stream);
                Require(data.GetProperty("data").GetString() == "fixture-response", "Resource bytes");
            }
            finally { await Issue(tools.IO, "Close", false, stream); }
        }
        await ExpectScript("const root = await navigator.storage.getDirectory(); await root.getDirectoryHandle('sample', {create:true}); return true;", true);
        var directory = await Send(tools.FileSystem, "GetDirectory", new CefSharp.DevTools.FileSystem.BucketFileSystemLocator
        {
            StorageKey = storageKey, PathComponents = Array.Empty<string>()
        });
        Require(directory.GetProperty("directory").GetProperty("nestedDirectories").EnumerateArray()
            .Any(item => item.GetString() == "sample"), "Origin private directory");
        await Send(tools.Storage, "TrackIndexedDBForStorageKey", storageKey);
        await Send(tools.Storage, "TrackCacheStorageForStorageKey", storageKey);
        await Send(tools.Storage, "SetStorageBucketTracking", storageKey, true);
        await ExpectScript("await navigator.storageBuckets.open('fixture'); return (await navigator.storageBuckets.keys()).includes('fixture');", true);
        await Send(tools.Storage, "DeleteStorageBucket", new CefSharp.DevTools.Storage.StorageBucket { StorageKey = storageKey, Name = "fixture" });
        await ExpectScript("""
            for (let i = 0; i < 100; ++i) {
                if (!(await navigator.storageBuckets.keys()).includes('fixture')) return true;
                await new Promise(resolve => setTimeout(resolve, 20));
            }
            return false;
            """, true);
        await Issue(tools.Storage, "SetStorageBucketTracking", false, storageKey, false);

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
        await ExpectScript("""
            const cache = await caches.open('cefsharp-cache');
            await cache.put('/payload', new Response('cache fixture'));
            return await (await cache.match('/payload')).text();
            """, "cache fixture");
        var responseBody = await Send(tools.CacheStorage, "RequestCachedResponse", cacheId, origin + "/payload",
            new List<CefSharp.DevTools.CacheStorage.Header>());
        Require(Encoding.UTF8.GetString(responseBody.GetProperty("response").GetProperty("body").GetBytesFromBase64()) == "cache fixture",
            "Cache response");
        await Send(tools.CacheStorage, "DeleteEntry", cacheId, origin + "/payload");
        await ExpectScript("return (await caches.match('/payload')) === undefined;", true);
        await Send(tools.Storage, "UntrackIndexedDBForStorageKey", storageKey);
        await Send(tools.Storage, "UntrackCacheStorageForStorageKey", storageKey);
        await Send(tools.CacheStorage, "DeleteCache", cacheId);
        await ExpectScript("return (await caches.keys()).length;", 0);
        await Send(tools.Storage, "ClearDataForOrigin", origin, "cookies");
        await ExpectScript("return document.cookie;", "");
        await ExpectScript("localStorage.setItem('cleanup', 'by-storage-key'); return localStorage.length;", 1);
        await Send(tools.Storage, "ClearDataForStorageKey", storageKey, "local_storage");
        await ExpectScript("return localStorage.length;", 0);

        const double quota = 12345678;
        await Send(tools.Storage, "OverrideQuotaForOrigin", origin, quota);
        try
        {
            var estimate = await Issue(tools.Storage, "GetUsageAndQuota", false, origin);
            Require(estimate.GetProperty("quota").GetDouble() == quota && estimate.GetProperty("overrideActive").GetBoolean(), "Quota override");
        }
        finally { await Issue(tools.Storage, "OverrideQuotaForOrigin", false, origin); }
        Require(!(await Issue(tools.Storage, "GetUsageAndQuota", false, origin)).GetProperty("overrideActive").GetBoolean(), "Quota reset");
        var paused = Channel.CreateUnbounded<RequestPausedEventArgs>();
        var challenge = new TaskCompletionSource<AuthRequiredEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<RequestPausedEventArgs> capture = (_, args) => paused.Writer.TryWrite(args);
        EventHandler<AuthRequiredEventArgs> authRequired = (_, args) => challenge.TrySetResult(args);
        tools.Fetch.RequestPaused += capture;
        tools.Fetch.AuthRequired += authRequired;
        try
        {
            await Issue(tools.Fetch, "Enable", false, new List<RequestPattern>
            {
                new() { UrlPattern = origin + "/intercept-*", RequestStage = RequestStage.Request },
                new() { UrlPattern = origin + "/response-*", RequestStage = RequestStage.Response }
            }, true);
            async Task<(Task<JavascriptResponse> Fetch, string Id)> Intercept(string path, bool responseStage)
            {
                var fetch = view.EvaluateScriptAsPromiseAsync(
                    $"return await fetch('/{path}').then(async r => r.status + ':' + await r.text(), () => 'failed');");
                var pendingRequest = await paused.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
                Require(pendingRequest.Request.Url == origin + "/" + path &&
                    pendingRequest.ResponseStatusCode.HasValue == responseStage && !string.IsNullOrEmpty(pendingRequest.RequestId),
                    "Intercepted request " + path);
                return (fetch, pendingRequest.RequestId);
            }
            async Task Check(Task<JavascriptResponse> task, string value)
            {
                var result = await task.WaitAsync(Timeout);
                Require(result.Success && Equals(result.Result, value), "Intercept result " + result.Result);
            }
            string ReadBody(JsonElement raw, string property)
            {
                string data = raw.GetProperty(property).GetString()!;
                return raw.TryGetProperty("base64Encoded", out var encoded) && encoded.GetBoolean()
                    ? Encoding.UTF8.GetString(Convert.FromBase64String(data)) : data;
            }

            var continued = await Intercept("intercept-continue", false);
            await Send(tools.Fetch, "ContinueRequest", continued.Id, null, null, null,
                new List<HeaderEntry> { new() { Name = "X-Intercepted", Value = "continue fixture" } });
            await Check(continued.Fetch, "200:continue fixture");
            var fulfilled = await Intercept("intercept-fulfill", false);
            var headers = new List<HeaderEntry> { new() { Name = "Content-Type", Value = "text/plain" } };
            await Send(tools.Fetch, "FulfillRequest", fulfilled.Id, 201, headers, null, Encoding.UTF8.GetBytes("fulfilled fixture"));
            await Check(fulfilled.Fetch, "201:fulfilled fixture");
            var failed = await Intercept("intercept-fail", false);
            await Send(tools.Fetch, "FailRequest", failed.Id, ErrorReason.Aborted);
            await Check(failed.Fetch, "failed");

            var response = await Intercept("response-body", true);
            var fullBody = await Send(tools.Fetch, "GetResponseBody", response.Id);
            Require(ReadBody(fullBody, "body") == "response fixture", "Paused response body");
            await Send(tools.Fetch, "ContinueResponse", response.Id);
            await Check(response.Fetch, "200:response fixture");

            var streaming = await Intercept("response-stream", true);
            var stream = await Send(tools.Fetch, "TakeResponseBodyAsStream", streaming.Id);
            string handle = stream.GetProperty("stream").GetString()!;
            var block = await Send(tools.IO, "Read", handle, null, 64);
            Require(ReadBody(block, "data") == "stream fixture", "Stream response body");
            await Send(tools.IO, "Close", handle);
            await Issue(tools.Fetch, "FulfillRequest", false, streaming.Id, 200, headers, null, Encoding.UTF8.GetBytes("stream replay"));
            await Check(streaming.Fetch, "200:stream replay");
            var guarded = await Intercept("intercept-auth", false);
            await Issue(tools.Fetch, "ContinueRequest", false, guarded.Id);
            var required = await challenge.Task.WaitAsync(Timeout);
            Require(required.Request.Url == origin + "/intercept-auth" && required.AuthChallenge.Realm == AuthRealm, "Basic authentication challenge");
            var credentials = new Fetch.AuthChallengeResponse
            {
                Response = Fetch.AuthChallengeResponseResponse.ProvideCredentials, Username = AuthUser, Password = AuthPassword
            };
            await Send(tools.Fetch, "ContinueWithAuth", required.RequestId, credentials);
            await Check(guarded.Fetch, "200:auth fixture");
            await Issue(tools.Fetch, "Disable", false);
        }
        finally
        {
            tools.Fetch.RequestPaused -= capture;
            tools.Fetch.AuthRequired -= authRequired;
        }

        async Task ObserveAuthenticator()
        {
            await Issue(tools.WebAuthn, "Enable", false, false);
            var created = await Send(tools.WebAuthn, "AddVirtualAuthenticator", VirtualAuthenticator());
            string id = created.GetProperty("authenticatorId").GetString()!;
            await Send(tools.WebAuthn, "SetUserVerified", id, true);
            await Send(tools.WebAuthn, "SetAutomaticPresenceSimulation", id, true);
            await Send(tools.WebAuthn, "SetResponseOverrideBits", id, false, false, false);
            await Send(tools.WebAuthn, "AddCredential", id, FixtureCredential());
            await Empty();
            await ExpectScript(CreateCredential, "public-key");
            var all = await Send(tools.WebAuthn, "GetCredentials", id);
            var only = all.GetProperty("credentials").EnumerateArray().Single();
            byte[] credentialId = only.GetProperty("credentialId").GetBytesFromBase64();
            await ExpectScript("return btoa(String.fromCharCode(...new Uint8Array(fixtureId)));", Convert.ToBase64String(credentialId));
            await Send(tools.WebAuthn, "SetCredentialProperties", id, credentialId, true, true, null, null, 4d);
            var updated = (await Send(tools.WebAuthn, "GetCredential", id, credentialId)).GetProperty("credential");
            Require(updated.GetProperty("signCount").GetDouble() == 4 && updated.GetProperty("backupState").GetBoolean(),
                "Credential properties");
            await Send(tools.WebAuthn, "RemoveCredential", id, credentialId);
            await Empty();
            await ExpectScript(CreateCredential, "public-key");
            await Send(tools.WebAuthn, "ClearCredentials", id);
            await Empty();
            await Send(tools.WebAuthn, "RemoveVirtualAuthenticator", id);
            await Issue(tools.WebAuthn, "Disable", false);

            async Task Empty() => Require((await Issue(tools.WebAuthn, "GetCredentials", false, id))
                .GetProperty("credentials").GetArrayLength() == 0, "Credential removal");
        }
        await ObserveWorker();
        async Task ObserveWorker()
        {
            string scope = origin + "/worker/";
            var active = new TaskCompletionSource<CefSharp.DevTools.ServiceWorker.ServiceWorkerVersion>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restarted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<CefSharp.DevTools.ServiceWorker.WorkerVersionUpdatedEventArgs> versions = (_, args) =>
            {
                foreach (var version in args.Versions.Where(v => v.ScriptURL == origin + "/worker.js" &&
                    v.Status == CefSharp.DevTools.ServiceWorker.ServiceWorkerVersionStatus.Activated))
                {
                    if (version.RunningStatus == CefSharp.DevTools.ServiceWorker.ServiceWorkerVersionRunningStatus.Stopped)
                        stopped.TrySetResult(version.VersionId);
                    if (version.RunningStatus != CefSharp.DevTools.ServiceWorker.ServiceWorkerVersionRunningStatus.Running) continue;
                    if (stopped.Task.IsCompleted) restarted.TrySetResult(version.VersionId);
                    else active.TrySetResult(version);
                }
            };
            tools.ServiceWorker.WorkerVersionUpdated += versions;
            try
            {
                await Issue(tools.ServiceWorker, "Enable", false);
                await ExpectScript(RegisterWorker, scope);
                var worker = await active.Task.WaitAsync(Timeout);
                await Send(tools.ServiceWorker, "StopWorker", worker.VersionId);
                Require(await stopped.Task.WaitAsync(Timeout) == worker.VersionId, "Stopped worker version");
                await Send(tools.ServiceWorker, "StartWorker", scope);
                Require(await restarted.Task.WaitAsync(Timeout) == worker.VersionId, "Restarted worker version");
                await Send(tools.ServiceWorker, "DeliverPushMessage", origin, worker.RegistrationId, "fixture");
                await Send(tools.ServiceWorker, "DispatchSyncEvent", origin, worker.RegistrationId, "once", true);
                await Send(tools.ServiceWorker, "DispatchPeriodicSyncEvent", origin, worker.RegistrationId, "repeat");
                await ExpectScript("""
                    for (let i = 0; i < 100 && workerMessages.length < 3; ++i)
                        await new Promise(resolve => setTimeout(resolve, 20));
                    return workerMessages.sort().join(',');
                    """, "periodic:repeat,push:fixture,sync:once:true");
                await Send(tools.ServiceWorker, "SetForceUpdateOnPageLoad", true);
                await Send(tools.ServiceWorker, "UpdateRegistration", scope);
                await Send(tools.ServiceWorker, "SkipWaiting", scope);
                await Issue(tools.ServiceWorker, "SetForceUpdateOnPageLoad", false, false);
                await Send(tools.ServiceWorker, "Unregister", scope);
                await ExpectScript("""
                    for (let i = 0; i < 100; ++i) {
                        if (!await navigator.serviceWorker.getRegistration('/worker/')) return true;
                        await new Promise(resolve => setTimeout(resolve, 20));
                    }
                    return false;
                    """, true);
                await Issue(tools.ServiceWorker, "Disable", false);
            }
            finally { tools.ServiceWorker.WorkerVersionUpdated -= versions; }
        }

        await Issue(tools.Page, "Enable", false);
        var captured = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Page.ScreencastFrameEventArgs> screen = (_, e) =>
        {
            if (e.Data.Length > 24 && e.Data[0] == 137 && e.Metadata.DeviceWidth > 0) captured.TrySetResult(e.SessionId);
        };
        tools.Page.ScreencastFrame += screen;
        try
        {
            await Send(tools.Page, "StartScreencast", CefSharp.DevTools.Page.StartScreencastFormat.Png, null, 160, 120);
            await ExpectScript("document.body.style.background = 'blue'; return document.body.style.background;", "blue");
            await Send(tools.Page, "ScreencastFrameAck", await captured.Task.WaitAsync(Timeout));
            await Send(tools.Page, "StopScreencast");
        }
        finally { tools.Page.ScreencastFrame -= screen; }

        var traced = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Tracing.TracingCompleteEventArgs> complete = (_, e) => traced.TrySetResult(!e.DataLossOccurred);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Tracing.BufferUsageEventArgs> usage = (_, _) => ready.TrySetResult();
        tools.Tracing.BufferUsage += usage;
        tools.Tracing.TracingComplete += complete;
        try
        {
            await Send(tools.Tracing, "Start", "blink.user_timing,disabled-by-default-memory-infra", null, 250d);
            await ready.Task.WaitAsync(Timeout);
            await Send(tools.Tracing, "RecordClockSyncMarker", "fixture-clock");
            await ExpectScript("return performance.mark('storage-trace-ready').name;", "storage-trace-ready");
            var dump = await Send(tools.Tracing, "RequestMemoryDump");
            Require(dump.GetProperty("success").GetBoolean() && !string.IsNullOrEmpty(dump.GetProperty("dumpGuid").GetString()), "Memory dump: " + dump);
            await Send(tools.Tracing, "End");
            Require(await traced.Task.WaitAsync(Timeout), "Trace completion");
        }
        finally
        {
            tools.Tracing.BufferUsage -= usage;
            tools.Tracing.TracingComplete -= complete;
        }

        async Task<JsonElement> Load(Func<Task<JsonElement>> action)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<CefSharp.DevTools.Page.LoadEventFiredEventArgs> loaded = (_, _) => completed.TrySetResult();
            tools.Page.LoadEventFired += loaded;
            try
            {
                var reply = await action();
                await completed.Task.WaitAsync(Timeout);
                return reply;
            }
            finally { tools.Page.LoadEventFired -= loaded; }
        }
        async Task WaitForTitle(string expected)
        {
            using var deadline = new CancellationTokenSource(Timeout);
            while (!deadline.IsCancellationRequested)
            {
                if (view.CanExecuteJavascriptInMainFrame)
                {
                    using var main = browser.MainFrame;
                    try
                    {
                        var current = await main.EvaluateScriptAsync("document.title").WaitAsync(deadline.Token);
                        if (current.Success && Equals(current.Result, expected) && view.CanExecuteJavascriptInMainFrame) return;
                    }
                    catch (TaskCanceledException) when (!deadline.IsCancellationRequested)
                    {
                        // Navigation can destroy the old context while the title read is in flight.
                    }
                }
                await Task.Delay(20);
            }
            throw new TimeoutException("Page title " + expected);
        }

        var history = await Issue(tools.Page, "GetNavigationHistory", false);
        int initialEntry = history.GetProperty("entries")[history.GetProperty("currentIndex").GetInt32()].GetProperty("id").GetInt32();
        var navigation = await Load(() => Send(tools.Page, "Navigate", origin + "/navigation-fixture"));
        Require(navigation.GetProperty("frameId").GetString() == frame && !navigation.TryGetProperty("errorText", out _), "Page navigate");
        await WaitForTitle("Navigation fixture");
        await ExpectScript("return getComputedStyle(document.querySelector('main')).color;", "rgb(17, 34, 51)");
        var stylesheet = await Send(tools.Page, "GetResourceContent", frame, origin + "/fixture.css");
        Require(stylesheet.GetProperty("content").GetString() == "main { color: rgb(17, 34, 51); }\n" &&
            !stylesheet.GetProperty("base64Encoded").GetBoolean(), "Stylesheet content");
        var lines = await Send(tools.Page, "SearchInResource", frame, origin + "/fixture.css", "rgb(17, 34, 51)", true, false);
        Require(lines.GetProperty("result")[0].GetProperty("lineNumber").GetDouble() == 0, "Stylesheet match");
        await ExpectScript("document.title = 'before reload'; return document.title;", "before reload");
        await Load(() => Send(tools.Page, "Reload", true));
        await WaitForTitle("Navigation fixture");
        await Send(tools.Page, "NavigateToHistoryEntry", initialEntry);
        await WaitForTitle("Storage");
        await Send(tools.Page, "SetDocumentContent", frame, "<!doctype html><title>Replacement fixture</title><main>replaced</main>");
        await WaitForTitle("Replacement fixture");
        await ExpectScript("return document.title + ':' + document.querySelector('main').textContent;", "Replacement fixture:replaced");
        Require((await view.LoadUrlAsync(origin.Replace("127.0.0.1", "localhost") + "/").WaitAsync(Timeout)).Success,
            "Authenticator origin");
        await ObserveAuthenticator();
        await Send(tools.Memory, "PrepareForLeakDetection");
        return records;
    }
}
#endif
