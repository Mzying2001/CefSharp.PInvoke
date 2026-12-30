#if LIVE_PROTOCOL
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.Callback;
using CefSharp.OffScreen;
using Auth = CefSharp.DevTools.WebAuthn;
using Background = CefSharp.DevTools.BackgroundService;
using Page = CefSharp.DevTools.Page;
using Tracing = CefSharp.DevTools.Tracing;
using Network = CefSharp.DevTools.Network;
using Worker = CefSharp.DevTools.ServiceWorker;
using Storage = CefSharp.DevTools.Storage;
using Fetch = CefSharp.DevTools.Fetch;
using WebAudio = CefSharp.DevTools.WebAudio;

internal sealed class LiveProtocolEventProbe : IDevToolsMessageObserver
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> incoming = new();

    public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters)
    {
        if (!incoming.TryGetValue(method, out var messages)) return;
        using var reader = new StreamReader(parameters, leaveOpen: true);
        messages.Enqueue(reader.ReadToEnd());
    }

    public void OnDevToolsAgentAttached(IBrowser browser) { }
    public void OnDevToolsAgentDetached(IBrowser browser) { }
    public void OnDevToolsMethodResult(IBrowser browser, int id, bool success, Stream result) { }
    public bool OnDevToolsMessage(IBrowser browser, Stream data) => false;
    public void Dispose() { }

    internal const string AdImage = "ad-marker.svg";

    private static void InstallImageRule(string profile)
    {
        // Chromium 158 indexes length-prefixed FilteringRules messages at profile startup.
        // One UrlRule from components/url_pattern_index/proto/rules.proto, all lengths < 128.
        string path = Directory.CreateDirectory(Path.Combine(profile, "Subresource Filter", "Unindexed Rules", "1.0.0.0")).FullName;
        File.WriteAllText(Path.Combine(path, "manifest.json"),
            """{"name":"Subresource Filter Rules","version":"1.0.0.0","manifest_version":2,"ruleset_format":1}""");
        byte[] pattern = Encoding.ASCII.GetBytes(AdImage);
        byte[] rule = [
            8, 1, 16, 1, 24, 4, // blocklist, any source, images only
            48, 1, 56, 1, 64, 1, 72, 0, // substring, no anchors, case insensitive
            82, (byte)pattern.Length, .. pattern
        ];
        File.WriteAllBytes(Path.Combine(path, "Filtering Rules"),
            [(byte)(rule.Length + 2), 10, (byte)rule.Length, .. rule]);
    }

    internal static void Run(string output)
    {
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        string profile = Directory.CreateTempSubdirectory("cefsharp-events-").FullName;
        InstallImageRule(profile);
        using var settings = new CefSettings { RootCachePath = profile, CachePath = Path.Combine(profile, "Default") };
        // DBSC headers are ignored on certificate errors, even if navigation was allowed.
        // Scope the exception to the ephemeral fixture key in this disposable process.
        using var fixtureKey = RSA.Create(2048);
        settings.CefCommandLineArgs["ignore-certificate-errors-spki-list"] =
            Convert.ToBase64String(SHA256.HashData(fixtureKey.ExportSubjectPublicKeyInfo()));
        string signalName = "cefsharp-detach-" + Guid.NewGuid().ToString("N");
        using var detach = new EventWaitHandle(false, EventResetMode.ManualReset, signalName);
        Environment.SetEnvironmentVariable(SelfHostProbe.Trace, profile);
        Environment.SetEnvironmentVariable(SelfHostProbe.DetachSignal, signalName);
        // Chromium writes its ephemeral browser endpoint into this run's private profile.
        settings.CefCommandLineArgs["remote-debugging-port"] = "0";
        settings.BrowserSubprocessPath = Environment.ProcessPath!;
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        // The localhost WebMCP fixture needs the experimental page registration API.
        settings.CefCommandLineArgs["enable-experimental-web-platform-features"] = "1";
        settings.CefCommandLineArgs["enable-features"] = "DeviceBoundSessions,DeviceBoundSessionsDevTools,EnablePrivateVerificationTokens";
        settings.CefCommandLineArgs["short-reporting-delay"] = "1";
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        try
        {
            var records = LiveStorageProbe.WithLoopback(origin => Observe(origin, detach, profile, fixtureKey)).GetAwaiter().GetResult();
            File.WriteAllText(output, JsonSerializer.Serialize(records));
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
    }

    private sealed class LocalPeer(string origin, string thumbprint) : CefSharp.Handler.RequestHandler
    {
        protected override bool OnCertificateError(IWebBrowser control, IBrowser browser, CefErrorCode errorCode,
            string requestUrl, ISslInfo info, IRequestCallback callback)
        {
            if (!requestUrl.StartsWith(origin + "/", StringComparison.Ordinal) || info.X509Certificate?.Thumbprint != thumbprint)
                return false;
            using (callback) callback.Continue(true);
            return true;
        }
    }

    private static async Task ObserveWebTransport(Func<string, object, Task> runScript)
    {
        using var resource = new StreamReader(typeof(LiveProtocolEventProbe).Assembly.GetManifestResourceStream("webtransport.py")!);
        var start = new System.Diagnostics.ProcessStartInfo("python")
        {
            ArgumentList = { "-B", "-c", resource.ReadToEnd() },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        using var server = System.Diagnostics.Process.Start(start)!;
        try
        {
            string config = await server.StandardOutput.ReadLineAsync().WaitAsync(Timeout)
                ?? throw new InvalidDataException("HTTP/3 endpoint failed to start. Check Python and aioquic.");
            using var document = JsonDocument.Parse(config);
            var port = document.RootElement.GetProperty("port").GetInt32();
            var hash = document.RootElement.GetProperty("hash").Deserialize<int[]>();
            await runScript($$"""
                const transport = new WebTransport('https://127.0.0.1:{{port}}/transport', {
                    serverCertificateHashes: [{algorithm:'sha-256', value:new Uint8Array({{JsonSerializer.Serialize(hash)}})}]
                });
                await transport.ready;
                transport.close({closeCode: 7, reason: 'fixture'});
                return (await transport.closed).closeCode === 7;
                """, true);
        }
        finally
        {
            server.StandardInput.Close();
            try { await server.WaitForExitAsync().WaitAsync(Timeout); }
            finally { if (!server.HasExited) server.Kill(); }
        }
    }

    // Minimal HTTP/2 responder for a single navigation and its hinted resource.
    private static async Task ServeHints(SslStream stream, CancellationToken token)
    {
        byte[] preface = new byte[24];
        await stream.ReadExactlyAsync(preface, token);
        if (Encoding.ASCII.GetString(preface) != "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n") throw new InvalidDataException("HTTP/2 preface");
        byte[] header = new byte[9];
        async Task Send(byte type, byte flags, byte[] content)
        {
            byte[] frame = new byte[9 + content.Length];
            frame[2] = checked((byte)content.Length);
            frame[3] = type;
            frame[4] = flags;
            Array.Copy(header, 5, frame, 5, 4);
            content.CopyTo(frame, 9);
            await stream.WriteAsync(frame, token);
        }
        await Send(4, 0, []); // SETTINGS
        while (true)
        {
            await stream.ReadExactlyAsync(header, token);
            int length = header[0] << 16 | header[1] << 8 | header[2];
            if (length > 16384) throw new InvalidDataException("HTTP/2 frame");
            await stream.ReadExactlyAsync(new byte[length], token);
            if (header[3] == 4 && header[4] == 0) await Send(4, 1, []);
            if (header[3] != 1) continue;
            if (header[8] == 1)
            {
                // HPACK literal :status (8) and link (45), without indexing.
                const string link = "</hint.js>; rel=preload; as=script";
                await Send(1, 4, [8, 3, 49, 48, 51, 15, 30, (byte)link.Length, .. Encoding.ASCII.GetBytes(link)]);
            }
            await Send(1, 4, [0x88, 15, 16, 9, .. "text/html"u8.ToArray()]);
            await Send(0, 1, "<!doctype html><title>Hints</title>"u8.ToArray());
        }
    }

    private static async Task ObserveHttps(ChromiumWebBrowser view, Network.NetworkClient network, RSA key, Task reported, Task<string>? hints = null)
    {
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        string origin = $"https://{listener.LocalEndpoint}";
        using var stop = new CancellationTokenSource();
        var token = stop.Token;
        var registration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Serve()
        {
            while (!token.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                using var stream = new SslStream(client.GetStream());
                try
                {
                    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ApplicationProtocols = hints != null ? [SslApplicationProtocol.Http2] : null
                    }, token);
                    if (hints != null)
                    {
                        await ServeHints(stream, token);
                        continue;
                    }
                    using var reader = new StreamReader(stream);
                    string? line = await reader.ReadLineAsync(token);
                    if (line == null) continue;
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                    if (line.StartsWith("POST /receive ", StringComparison.Ordinal))
                    {
                        // Successful uploads remove reports. A failed attempt updates the existing report ID.
                        await stream.WriteAsync("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                        continue;
                    }
                    if (line.StartsWith("POST /register ", StringComparison.Ordinal))
                    {
                        // Deliberately malformed session configuration gives a deterministic creation failure.
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1\r\nConnection: close\r\n\r\n{"u8.ToArray(), token);
                        registration.TrySetResult();
                        continue;
                    }
                    string session = line.StartsWith("GET /report ", StringComparison.Ordinal)
                        ? "Secure-Session-Registration: (ES256 RS256);path=\"/register\";challenge=\"fixture\"\r\n" : "";
                    const string content = "<!doctype html><title>Storage</title><script>window.flag=true;</script>";
                    string reply = $"HTTP/1.1 200 OK\r\n{session}Reporting-Endpoints: fixture=\"{origin}/receive\"\r\n" +
                        $"Content-Security-Policy-Report-Only: script-src 'none'; report-to fixture\r\nContent-Type: text/html\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n{content}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), token);
                }
                catch (IOException) { }
                catch (System.Security.Authentication.AuthenticationException) { }
            }
        }
        var server = Task.WhenAll(Serve(), Serve(), Serve());
        var navigation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void CaptureNavigation(object? sender, Network.RequestWillBeSentEventArgs args)
        {
            if (args.Request.Url == origin + "/report") navigation.TrySetResult(args.RequestId);
        }
        if (hints != null) network.RequestWillBeSent += CaptureNavigation;
        var original = view.RequestHandler;
        view.RequestHandler = new LocalPeer(origin, certificate.Thumbprint);
        try
        {
            if (hints == null) await network.EnableReportingApiAsync(true).WaitAsync(Timeout);
            if (!(await view.LoadUrlAsync(origin + "/report").WaitAsync(Timeout)).Success) throw new InvalidDataException("Report page");
            if (hints != null)
            {
                if (await navigation.Task.WaitAsync(Timeout) != await hints.WaitAsync(Timeout))
                    throw new InvalidDataException("Early hints navigation");
                return;
            }
            await registration.Task.WaitAsync(Timeout);
            // Delivery attempts run on the network service scheduler after navigation.
            await reported.WaitAsync(TimeSpan.FromSeconds(35));
        }
        finally
        {
            if (hints != null) network.RequestWillBeSent -= CaptureNavigation;
            view.RequestHandler = original;
            stop.Cancel();
            try { await server.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private static async Task<List<object>> Observe(string origin, EventWaitHandle detach, string profilePath, RSA fixtureKey)
    {
        using var view = new ChromiumWebBrowser("data:text/html,<title>Events</title><main></main>");
        if (!(await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success)
            throw new InvalidDataException("Initial navigation");
        var browser = view.GetBrowser();
        using var probe = new LiveProtocolEventProbe();
        using var registration = await Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().AddDevToolsMessageObserver(probe)).WaitAsync(Timeout);
        using var tools = browser.GetDevToolsClient();
        object? recoveryCommand = null;
        object? windowCommand = null;
        var watches = new List<(object Target, EventInfo Event, Delegate Handler, Func<Task<object>> Observe)>();
        Task<string> Watch<T>(object source, string domain, string name, Func<T, string?> typed, Func<JsonElement, string, bool> match)
        {
            string query = domain + "." + char.ToLowerInvariant(name[0]) + name[1..];
            var raw = new ConcurrentQueue<string>();
            if (!probe.incoming.TryAdd(query, raw)) throw new InvalidDataException(query);
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<T> listener = (_, e) =>
            {
                try
                {
                    var value = typed(e);
                    if (value != null) completion.TrySetResult(value);
                }
                catch (Exception ex) { completion.TrySetException(ex); }
            };
            var evt = source.GetType().GetEvent(name) ?? throw new MissingMemberException(source.GetType().FullName, name);
            evt.AddEventHandler(source, listener);
            async Task<object> Result()
            {
                string typedValue;
                try { typedValue = await completion.Task.WaitAsync(Timeout); }
                catch (TimeoutException ex) { throw new TimeoutException(query + " typed delivery", ex); }
                foreach (string json in raw)
                {
                    using var body = JsonDocument.Parse(json);
                    if (!match(body.RootElement, typedValue)) continue;
                    return new
                    {
                        query, type = source.GetType().FullName, evt.Name,
                        token = $"0x{evt.MetadataToken:x8}",
                        add = $"0x{evt.AddMethod!.MetadataToken:x8}",
                        remove = $"0x{evt.RemoveMethod!.MetadataToken:x8}",
                        typed = typedValue, raw = json,
                        command = query == "Target.targetCrashed" ? recoveryCommand :
                            query == "FedCm.dialogShown" ? windowCommand : null
                    };
                }
                throw new InvalidDataException(query + " raw delivery");
            }
            watches.Add((source, evt, listener, Result));
            return completion.Task;
        }
        static string? Read(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

        async Task ObserveAdImage(CefSharp.DevTools.DevToolsClient client, List<object> records)
        {
            await client.DOM.EnableAsync().WaitAsync(Timeout);
            var setup = await client.Runtime.EvaluateAsync("""
                const marker = document.createElement('img');
                marker.id = 'marker';
                marker.width = 180;
                marker.height = 120;
                document.body.append(marker);
                """).WaitAsync(Timeout);
            if (setup.ExceptionDetails != null) throw new InvalidDataException("Ad image setup");
            var root = (await client.DOM.GetDocumentAsync(depth: -1).WaitAsync(Timeout)).Root;
            int node = (await client.DOM.QuerySelectorAsync(root.NodeId, "#marker").WaitAsync(Timeout)).NodeId;
            if (node <= 0) throw new InvalidDataException("Ad image node");
            const string rule = AdImage + "$image";
            _ = Watch<CefSharp.DevTools.DOM.AdRelatedStateUpdatedEventArgs>(client.DOM, "DOM", "AdRelatedStateUpdated",
                e => e.NodeId == node && e.AdProvenance?.FilterlistRule == rule ? e.NodeId.ToString() : null,
                (raw, id) => Read(raw, "nodeId") == id && Read(raw.GetProperty("adProvenance"), "filterlistRule") == rule);
            var watch = watches[^1];
            try
            {
                var load = await client.Runtime.EvaluateAsync($"marker.src = '/{AdImage}'; marker.decode()",
                    awaitPromise: true).WaitAsync(Timeout);
                if (load.ExceptionDetails != null) throw new InvalidDataException("Ad image decode");
                records.Add(await watch.Observe());
            }
            finally
            {
                watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
                watches.RemoveAt(watches.Count - 1);
            }
        }

        async Task ObservePageFixtures(List<object> records)
        {
            string index = Path.Combine(profilePath, "Subresource Filter", "Indexed Rules");
            using var indexing = new CancellationTokenSource(Timeout);
            while (!Directory.Exists(index) || !Directory.EnumerateFiles(index, "Ruleset Data", SearchOption.AllDirectories).Any())
                await Task.Delay(50, indexing.Token);
            using var page = new ChromiumWebBrowser(origin + "/");
            if (!(await page.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success)
                throw new InvalidDataException("Compilation cache navigation");
            var target = page.GetBrowser();
            using var messages = await Cef.UIThreadTaskFactory.StartNew(() => target.GetHost().AddDevToolsMessageObserver(probe));
            using var client = target.GetDevToolsClient();
            await client.Page.EnableAsync().WaitAsync(Timeout);
            await ObserveAdImage(client, records);
            string url = origin + "/compile.js";
            int deliveries = 0;
            _ = Watch<Page.CompilationCacheProducedEventArgs>(client.Page, "Page", "CompilationCacheProduced",
                e =>
                {
                    Interlocked.Increment(ref deliveries);
                    return e.Url == url && e.Data.Length > 0 ? Convert.ToHexString(SHA256.HashData(e.Data)) : null;
                },
                (raw, digest) => Read(raw, "url") == url &&
                    Convert.ToHexString(SHA256.HashData(raw.GetProperty("data").GetBytesFromBase64())) == digest);
            var watch = watches[^1];
            try
            {
                var requested = await client.Page.ProduceCompilationCacheAsync(
                    new[] { new Page.CompilationCacheParams { Url = url, Eager = true } }).WaitAsync(Timeout);
                if (!requested.Success) throw new InvalidDataException("Compilation cache request");
                var executed = await page.EvaluateScriptAsPromiseAsync("""
                    return await new Promise((resolve, reject) => {
                        const script = document.createElement('script');
                        script.src = '/compile.js';
                        script.onload = () => resolve(window.compiledFixture === 42);
                        script.onerror = reject;
                        document.body.append(script);
                    });
                    """).WaitAsync(Timeout);
                if (!executed.Success || executed.Result is not true)
                    throw new InvalidDataException("Compilation cache script");
                records.Add(await watch.Observe());
                if (Volatile.Read(ref deliveries) != 1) throw new InvalidDataException("Duplicate cache event");
            }
            finally
            {
                watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
                watches.RemoveAt(watches.Count - 1);
            }

            // Paint notifications may be empty. Only the new main document's script is evidence.
            string coverageUrl = origin + "/coverage.html";
            await client.Profiler.EnableAsync().WaitAsync(Timeout);
            _ = Watch<CefSharp.DevTools.Profiler.PreciseCoverageDeltaUpdateEventArgs>(
                client.Profiler, "Profiler", "PreciseCoverageDeltaUpdate",
                e => e.Occasion == "DomContentLoaded" ? e.Result.SingleOrDefault(script =>
                    script.Url == coverageUrl && script.Functions.Any(fn => fn.FunctionName == "covered" &&
                        fn.Ranges.Count == 1 && fn.Ranges[0].Count == 1))?.ScriptId : null,
                (raw, id) => Read(raw, "occasion") == "DomContentLoaded" &&
                    raw.GetProperty("result").EnumerateArray().Any(script =>
                        Read(script, "scriptId") == id && Read(script, "url") == coverageUrl));
            var delta = watches[^1];
            try
            {
                await client.Profiler.StartPreciseCoverageAsync(callCount: true, detailed: true, allowTriggeredUpdates: true)
                    .WaitAsync(Timeout);
                if (!(await page.LoadUrlAsync(coverageUrl).WaitAsync(Timeout)).Success)
                    throw new InvalidDataException("Coverage navigation");
                records.Add(await delta.Observe());
                await client.Profiler.StopPreciseCoverageAsync().WaitAsync(Timeout);
            }
            finally
            {
                delta.Event.RemoveEventHandler(delta.Target, delta.Handler);
                watches.RemoveAt(watches.Count - 1);
                await client.Profiler.DisableAsync().WaitAsync(Timeout);
            }
        }

        async Task ObserveDevicePrompt(CefSharp.DevTools.DevToolsClient client)
        {
            // Bluetooth emulation is browser-scoped. Observe DeviceAccess through the page client.
            var endpoint = File.ReadAllLines(Path.Combine(profilePath, "DevToolsActivePort"));
            if (endpoint.Length != 2 || !endpoint[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
                throw new InvalidDataException("Browser endpoint");
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            using var deadline = new CancellationTokenSource(Timeout);
            var token = deadline.Token;
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{ushort.Parse(endpoint[0])}{endpoint[1]}"), token);
            var request = """{"id":1,"method":"BluetoothEmulation.enable","params":{"state":"powered-on","leSupported":true}}""";
            await socket.SendAsync(Encoding.UTF8.GetBytes(request).AsMemory(), WebSocketMessageType.Text, true, token);
            var buffer = new byte[4096];
            var reply = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (!reply.EndOfMessage || reply.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("Bluetooth setup response");
            using var json = JsonDocument.Parse(buffer.AsMemory(0, reply.Count));
            if (json.RootElement.GetProperty("id").GetInt32() != 1 || !json.RootElement.TryGetProperty("result", out _))
                throw new InvalidDataException("Bluetooth setup failed");
            var prompted = Watch<CefSharp.DevTools.DeviceAccess.DeviceRequestPromptedEventArgs>(
                client.DeviceAccess, "DeviceAccess", "DeviceRequestPrompted",
                e => e.Devices.Count == 0 ? e.Id : null,
                (raw, id) => Read(raw, "id") == id && raw.GetProperty("devices").GetArrayLength() == 0);
            await client.DeviceAccess.EnableAsync().WaitAsync(token);
            try
            {
                var requestDevice = await client.Runtime.EvaluateAsync("""
                    window.fixtureDevice = navigator.bluetooth.requestDevice({acceptAllDevices:true})
                        .then(() => 'unexpected', error => error.name); true
                    """, userGesture: true).WaitAsync(token);
                if (requestDevice.ExceptionDetails != null) throw new InvalidDataException("Device request");
                await client.DeviceAccess.CancelPromptAsync(await prompted.WaitAsync(token)).WaitAsync(token);
                var canceled = await client.Runtime.EvaluateAsync("fixtureDevice", awaitPromise: true).WaitAsync(token);
                if (canceled.Result.Value?.ToString() != "NotFoundError")
                    throw new InvalidDataException("Device cancellation: " + canceled.Result.Value);
            }
            finally { await client.DeviceAccess.DisableAsync().WaitAsync(Timeout); }
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        }

        async Task ObserveChrome(List<object> records)
        {
            using var chrome = new ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
            using var info = new WindowInfo();
            info.SetAsPopup(IntPtr.Zero, "Browser command fixture");
            info.RuntimeStyle = CefRuntimeStyle.Chrome;
            chrome.CreateBrowser(info);
            await chrome.WaitForInitialLoadAsync().WaitAsync(Timeout);
            var target = chrome.GetBrowser();
            using var messages = await Cef.UIThreadTaskFactory.StartNew(() => target.GetHost().AddDevToolsMessageObserver(probe));
            using var client = target.GetDevToolsClient();
            string provider = origin.Replace("127.0.0.1", "localhost");
            int start = watches.Count;
            var shown = Watch<CefSharp.DevTools.FedCm.DialogShownEventArgs>(client.FedCm, "FedCm", "DialogShown",
                e => e.Accounts.Single().AccountId == "test" && e.Accounts[0].IdpConfigUrl == provider + "/config.json"
                    ? e.DialogId : null, (raw, value) => Read(raw, "dialogId") == value);
            var closed = Watch<CefSharp.DevTools.FedCm.DialogClosedEventArgs>(client.FedCm, "FedCm", "DialogClosed",
                e => e.DialogId, (raw, value) => Read(raw, "dialogId") == value);
            try
            {
                var window = await client.Browser.GetWindowForTargetAsync().WaitAsync(Timeout);
                using (var audit = new LiveProtocolProbe())
                using (await Cef.UIThreadTaskFactory.StartNew(() => target.GetHost().AddDevToolsMessageObserver(audit)))
                {
                    async Task<object> Command(CefSharp.DevTools.Browser.BrowserCommandId id)
                    {
                        var result = await client.Browser.ExecuteBrowserCommandAsync(id).WaitAsync(Timeout);
                        var raw = await audit.NextReplyAsync();
                        if (!result.Success || result.MessageId != raw.Id || !raw.Success || raw.Browser != target.Identifier)
                            throw new InvalidDataException("Browser command reply");
                        var owner = client.Browser.GetType();
                        var method = owner.GetMethod(nameof(client.Browser.ExecuteBrowserCommandAsync))!;
                        return new
                        {
                            type = owner.FullName, method.Name, token = $"0x{method.MetadataToken:x8}",
                            query = "Browser.ExecuteBrowserCommand", raw.Browser, raw.Id, raw.Success, raw.Json,
                            decoding = (string?)null, model = result.GetType().FullName, window.WindowId, action = id.ToString()
                        };
                    }
                    windowCommand = new[]
                    {
                        await Command(CefSharp.DevTools.Browser.BrowserCommandId.OpenTabSearch),
                        await Command(CefSharp.DevTools.Browser.BrowserCommandId.CloseTabSearch)
                    };
                }
                if ((await client.Browser.GetWindowForTargetAsync().WaitAsync(Timeout)).WindowId != window.WindowId)
                    throw new InvalidDataException("Browser window changed");
                await client.FedCm.EnableAsync(true).WaitAsync(Timeout);
                await chrome.LoadUrlAsync(provider + "/login").WaitAsync(Timeout);
                var login = await client.Runtime.EvaluateAsync("navigator.login.setStatus('logged-in')", awaitPromise: true).WaitAsync(Timeout);
                if (login.ExceptionDetails != null) throw new InvalidDataException("Local identity provider");
                await chrome.LoadUrlAsync(origin + "/").WaitAsync(Timeout);
                await client.Runtime.EvaluateAsync($$"""
                    window.fixtureLogin = navigator.credentials.get({identity: {providers: [
                        {configURL:'{{provider}}/config.json',clientId:'test'}
                    ] } }).then(() => 'unexpected', error => error.name); true
                    """, userGesture: true).WaitAsync(Timeout);
                string dialog = await shown.WaitAsync(Timeout);
                await client.FedCm.DismissDialogAsync(dialog, false).WaitAsync(Timeout);
                if (await closed.WaitAsync(Timeout) != dialog) throw new InvalidDataException("FedCM dialog identity");
                var dismissed = await client.Runtime.EvaluateAsync("fixtureLogin", awaitPromise: true).WaitAsync(Timeout);
                if (dismissed.Result.Value?.ToString() != "NetworkError") throw new InvalidDataException("FedCM dismissal: " + dismissed.Result.Value);
                await ObserveDevicePrompt(client);
                records.AddRange(await Task.WhenAll(watches.Skip(start).Select(w => w.Observe())));
            }
            finally
            {
                foreach (var watch in watches.Skip(start)) watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
                watches.RemoveRange(start, watches.Count - start);
            }
        }

        async Task ObserveFetch()
        {
            int start = watches.Count;
            int deliveries = 0;
            var continued = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = Watch<Fetch.RequestPausedEventArgs>(tools.Fetch, "Fetch", "RequestPaused", e =>
            {
                Interlocked.Increment(ref deliveries);
                if (e.Request.Method != "GET" || e.ResponseStatusCode.HasValue) return null;
                if (e.Request.Url == origin + "/intercept-continue") continued.TrySetResult(e.RequestId);
                return e.Request.Url == origin + "/intercept-auth" ? e.RequestId : null;
            }, (raw, id) => Read(raw, "requestId") == id);
            var challenge = Watch<Fetch.AuthRequiredEventArgs>(tools.Fetch, "Fetch", "AuthRequired", e =>
            {
                Interlocked.Increment(ref deliveries);
                return e.Request.Method == "GET" && e.Request.Url == origin + "/intercept-auth" &&
                    e.AuthChallenge.Source.ToString() == "Server" && e.AuthChallenge.Realm == LiveStorageProbe.AuthRealm
                    ? e.RequestId : null;
            }, (raw, id) => Read(raw, "requestId") == id);

            async Task Request(string path, string expected)
            {
                var result = await view.EvaluateScriptAsPromiseAsync(
                    $"const r = await fetch('/{path}'); return r.status + ':' + await r.text();").WaitAsync(Timeout);
                if (!result.Success || !Equals(result.Result, expected)) throw new InvalidDataException(path + " response");
            }
            await tools.Fetch.EnableAsync(new List<Fetch.RequestPattern>
            {
                new() { UrlPattern = origin + "/intercept-*", RequestStage = Fetch.RequestStage.Request }
            }, true).WaitAsync(Timeout);
            try
            {
                var first = Request("intercept-continue", "200:continue fixture");
                var firstId = await continued.Task.WaitAsync(Timeout);
                await tools.Fetch.ContinueRequestAsync(firstId, null, null, null,
                    new List<Fetch.HeaderEntry> { new() { Name = "X-Intercepted", Value = "continue fixture" } }).WaitAsync(Timeout);
                await first;
                var guarded = Request("intercept-auth", "200:auth fixture");
                var id = await paused.WaitAsync(Timeout);
                await tools.Fetch.ContinueRequestAsync(id).WaitAsync(Timeout);
                if (id == firstId || await challenge.WaitAsync(Timeout) != id) throw new InvalidDataException("Fetch challenge ID");
                await tools.Fetch.ContinueWithAuthAsync(id, new Fetch.AuthChallengeResponse
                {
                    Response = Fetch.AuthChallengeResponseResponse.ProvideCredentials,
                    Username = LiveStorageProbe.AuthUser, Password = LiveStorageProbe.AuthPassword
                }).WaitAsync(Timeout);
                await guarded;

                foreach (var watch in watches.Skip(start)) watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
                int before = Volatile.Read(ref deliveries);
                var last = Request("intercept-fulfill", "200:after removal");
                using var timeout = new CancellationTokenSource(Timeout);
                string? lastId = null;
                while (lastId == null)
                {
                    foreach (var json in probe.incoming["Fetch.requestPaused"])
                    {
                        using var body = JsonDocument.Parse(json);
                        if (Read(body.RootElement.GetProperty("request"), "url") == origin + "/intercept-fulfill")
                            lastId = Read(body.RootElement, "requestId");
                    }
                    if (lastId == null) await Task.Delay(10, timeout.Token);
                }
                await tools.Fetch.FulfillRequestAsync(lastId, 200,
                    new List<Fetch.HeaderEntry> { new() { Name = "Content-Type", Value = "text/plain" } },
                    null, Encoding.UTF8.GetBytes("after removal")).WaitAsync(Timeout);
                await last;
                if (Volatile.Read(ref deliveries) != before) throw new InvalidDataException("Fetch handler removal");
            }
            finally { await tools.Fetch.DisableAsync().WaitAsync(Timeout); }
        }

        async Task ObserveAudio()
        {
            string? context = null;
            string? gain = null;
            string? parameter = null;
            int contextsDelivered = 0;
            var created = Watch<WebAudio.ContextCreatedEventArgs>(tools.WebAudio, "WebAudio", "ContextCreated",
                e =>
                {
                    if (e.Context.ContextType.ToString() != "Offline" || e.Context.SampleRate != 48000) return null;
                    Interlocked.Increment(ref contextsDelivered);
                    return e.Context.ContextId;
                },
                (raw, value) => Read(raw.GetProperty("context"), "contextId") == value);
            var listener = Watch<WebAudio.AudioListenerCreatedEventArgs>(tools.WebAudio, "WebAudio", "AudioListenerCreated",
                e => e.Listener.ListenerId, (raw, value) => Read(raw.GetProperty("listener"), "listenerId") == value);
            var node = Watch<WebAudio.AudioNodeCreatedEventArgs>(tools.WebAudio, "WebAudio", "AudioNodeCreated",
                e => e.Node.NodeType == "Gain" && e.Node.ContextId == context ? e.Node.NodeId : null,
                (raw, value) => Read(raw.GetProperty("node"), "contextId") == context && Read(raw.GetProperty("node"), "nodeId") == value);
            var param = Watch<WebAudio.AudioParamCreatedEventArgs>(tools.WebAudio, "WebAudio", "AudioParamCreated",
                e => e.Param.ContextId == context && e.Param.ParamType == "gain" && e.Param.DefaultValue == 1 ? e.Param.ParamId : null,
                (raw, value) => Read(raw.GetProperty("param"), "contextId") == context && Read(raw.GetProperty("param"), "paramId") == value);
            _ = Watch<WebAudio.ContextWillBeDestroyedEventArgs>(tools.WebAudio, "WebAudio", "ContextWillBeDestroyed",
                e => e.ContextId == context ? context : null, (raw, value) => Read(raw, "contextId") == value);
            _ = Watch<WebAudio.AudioListenerWillBeDestroyedEventArgs>(tools.WebAudio, "WebAudio", "AudioListenerWillBeDestroyed",
                e => e.ContextId == context ? e.ListenerId : null, (raw, value) => Read(raw, "listenerId") == value);
            _ = Watch<WebAudio.AudioNodeWillBeDestroyedEventArgs>(tools.WebAudio, "WebAudio", "AudioNodeWillBeDestroyed",
                e => e.ContextId == context ? e.NodeId : null, (raw, value) => Read(raw, "nodeId") == value);
            _ = Watch<WebAudio.AudioParamWillBeDestroyedEventArgs>(tools.WebAudio, "WebAudio", "AudioParamWillBeDestroyed",
                e => e.ContextId == context && listener.IsCompletedSuccessfully && e.NodeId == listener.Result ? e.ParamId : null, (raw, value) => Read(raw, "paramId") == value);
            var changed = Watch<WebAudio.ContextChangedEventArgs>(tools.WebAudio, "WebAudio", "ContextChanged",
                e => e.Context.ContextId == context && e.Context.ContextState.ToString() == "Closed" ? e.Context.ContextId : null,
                (raw, value) => Read(raw.GetProperty("context"), "contextId") == value && Read(raw.GetProperty("context"), "contextState") == "closed");
            bool Edge(JsonElement body, string destination, string source) =>
                Read(body, "contextId") == context && Read(body, "destinationId") == destination &&
                Read(body, "sourceId") == source && body.GetProperty("sourceOutputIndex").GetInt32() == 0;
            var connected = Watch<WebAudio.NodesConnectedEventArgs>(tools.WebAudio, "WebAudio", "NodesConnected",
                e => e.ContextId == context && e.DestinationId == gain && e.SourceOutputIndex == 0 && e.DestinationInputIndex == 0 ? e.SourceId : null,
                (raw, value) => Edge(raw, gain!, value) && raw.GetProperty("destinationInputIndex").GetInt32() == 0);
            var disconnected = Watch<WebAudio.NodesDisconnectedEventArgs>(tools.WebAudio, "WebAudio", "NodesDisconnected",
                e => e.ContextId == context && e.DestinationId == gain && e.SourceOutputIndex == 0 && e.DestinationInputIndex == 0 ? e.SourceId : null,
                (raw, value) => Edge(raw, gain!, value) && raw.GetProperty("destinationInputIndex").GetInt32() == 0);
            var bound = Watch<WebAudio.NodeParamConnectedEventArgs>(tools.WebAudio, "WebAudio", "NodeParamConnected",
                e => e.ContextId == context && e.DestinationId == parameter && e.SourceOutputIndex == 0 ? e.SourceId : null,
                (raw, value) => Edge(raw, parameter!, value));
            var unbound = Watch<WebAudio.NodeParamDisconnectedEventArgs>(tools.WebAudio, "WebAudio", "NodeParamDisconnected",
                e => e.ContextId == context && e.DestinationId == parameter && e.SourceOutputIndex == 0 ? e.SourceId : null,
                (raw, value) => Edge(raw, parameter!, value));
            async Task Script(string script, object expected)
            {
                var result = await view.EvaluateScriptAsPromiseAsync(script).WaitAsync(Timeout);
                if (!result.Success || !Equals(result.Result, expected)) throw new InvalidDataException("WebAudio fixture " + result.Message);
            }

            await tools.WebAudio.EnableAsync().WaitAsync(Timeout);
            try
            {
                await Script("""
                    window.audioFrame = document.body.appendChild(document.createElement('iframe'));
                    window.fixtureAudio = new audioFrame.contentWindow.OfflineAudioContext(1, 4800, 48000);
                    return fixtureAudio.sampleRate;
                    """, 48000);
                context = await created.WaitAsync(Timeout);
                await listener.WaitAsync(Timeout);
                await Script("window.fixtureGain = fixtureAudio.createGain(); return fixtureGain.gain.value;", 1);
                gain = await node.WaitAsync(Timeout);
                parameter = await param.WaitAsync(Timeout);
                await Script("""
                    window.fixtureSource = fixtureAudio.createConstantSource();
                    fixtureSource.connect(fixtureGain);
                    fixtureSource.connect(fixtureGain.gain);
                    return true;
                    """, true);
                string source = await connected.WaitAsync(Timeout);
                if (source == gain || await bound.WaitAsync(Timeout) != source) throw new InvalidDataException("Audio graph connection IDs");
                await Script("fixtureSource.disconnect(fixtureGain); fixtureSource.disconnect(fixtureGain.gain); return true;", true);
                if (await disconnected.WaitAsync(Timeout) != source || await unbound.WaitAsync(Timeout) != source)
                    throw new InvalidDataException("Audio graph disconnection IDs");
                await Script("return (await fixtureAudio.startRendering()).length;", 4800);
                await changed.WaitAsync(Timeout);
                await Script("audioFrame.remove(); window.audioFrame = window.fixtureSource = window.fixtureGain = window.fixtureAudio = null; return true;", true);
                await tools.HeapProfiler.CollectGarbageAsync().WaitAsync(Timeout);
                var contextWatch = watches.Single(watch => watch.Event.Name == "ContextCreated");
                contextWatch.Event.RemoveEventHandler(contextWatch.Target, contextWatch.Handler);
                var second = await tools.Runtime.EvaluateAsync(
                    "globalThis.anotherAudio = new OfflineAudioContext(1, 4800, 48000); anotherAudio.sampleRate",
                    returnByValue: true).WaitAsync(Timeout);
                bool anotherContext = probe.incoming["WebAudio.contextCreated"].Any(json =>
                {
                    using var body = JsonDocument.Parse(json);
                    return Read(body.RootElement.GetProperty("context"), "contextId") != context;
                });
                if (second.ExceptionDetails != null || second.Result.Value?.ToString() != "48000" ||
                    !anotherContext || Volatile.Read(ref contextsDelivered) != 1)
                    throw new InvalidDataException("WebAudio context event unsubscription");
            }
            catch (TimeoutException ex)
            {
                string raw = string.Join(Environment.NewLine, probe.incoming.Where(pair => pair.Key.StartsWith("WebAudio.", StringComparison.Ordinal))
                    .Select(pair => pair.Key + " " + string.Join(" ", pair.Value)));
                throw new InvalidDataException(raw, ex);
            }
            finally { await tools.WebAudio.DisableAsync().WaitAsync(Timeout); }
        }

        int node = 0, inserted = 0;
        int childContext = 0;
        string? removedSheet = null;
        const string script = "cefsharp-live-events.js";
        const string world = "cefsharp-event-world";
        const string binding = "cefsharpEventBinding";
        const string payload = "cefsharp-event-payload";
        const string exception = "cefsharp-event-exception";
        const string nextPage = "data:text/html,<title>Next</title><main>next-fixture</main>";
        const string childPage = "data:text/html,<title>Child</title>";
        int navigating = 0;
        int debugging = 0;
        int shadowHost = 0;
        int detachedShadowHost = 0, shadowDeliveriesAfterRemoval = 0;
        int chooserBackend = 0;
        var attribute = Watch<CefSharp.DevTools.DOM.AttributeRemovedEventArgs>(tools.DOM, "DOM", "AttributeRemoved",
            e => e.NodeId == node && e.Name == "data-fixture" ? e.NodeId.ToString() : null,
            (raw, value) => Read(raw, "nodeId") == value && Read(raw, "name") == "data-fixture");
        var child = Watch<CefSharp.DevTools.DOM.ChildNodeInsertedEventArgs>(tools.DOM, "DOM", "ChildNodeInserted",
            e => e.ParentNodeId == node && e.Node.NodeName == "SPAN" ? e.Node.NodeId.ToString() : null,
            (raw, value) => Read(raw, "parentNodeId") == node.ToString() && Read(raw.GetProperty("node"), "nodeId") == value);
        var removal = Watch<CefSharp.DevTools.DOM.ChildNodeRemovedEventArgs>(tools.DOM, "DOM", "ChildNodeRemoved",
            e => e.ParentNodeId == node && e.NodeId == inserted ? e.NodeId.ToString() : null,
            (raw, value) => Read(raw, "parentNodeId") == node.ToString() && Read(raw, "nodeId") == value);
        var changedText = Watch<CefSharp.DevTools.DOM.CharacterDataModifiedEventArgs>(tools.DOM, "DOM", "CharacterDataModified",
            e => e.CharacterData == "updated text" ? e.NodeId.ToString() : null,
            (raw, value) => Read(raw, "characterData") == "updated text" && Read(raw, "nodeId") == value);
        var shadow = Watch<CefSharp.DevTools.DOM.ShadowRootPushedEventArgs>(tools.DOM, "DOM", "ShadowRootPushed",
            e =>
            {
                if (e.HostId == detachedShadowHost) Interlocked.Increment(ref shadowDeliveriesAfterRemoval);
                return e.HostId == shadowHost && e.Root.ShadowRootType?.ToString() == "Open" ? e.Root.NodeId.ToString() : null;
            },
            (raw, value) => Read(raw, "hostId") == shadowHost.ToString() &&
                Read(raw.GetProperty("root"), "nodeId") == value && Read(raw.GetProperty("root"), "shadowRootType") == "open");
        _ = Watch<EventArgs>(tools.DOM, "DOM", "DocumentUpdated", _ => Volatile.Read(ref navigating) == 1 ? "updated" : null,
            (raw, _) => raw.ValueKind == JsonValueKind.Object);
        _ = Watch<CefSharp.DevTools.CSS.StyleSheetAddedEventArgs>(tools.CSS, "CSS", "StyleSheetAdded",
            e => e.Header.Origin.ToString() == "Inspector" ? e.Header.StyleSheetId : null,
            (raw, value) => Read(raw.GetProperty("header"), "origin") == "inspector" && Read(raw.GetProperty("header"), "styleSheetId") == value);
        var inlineSheet = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.CSS.StyleSheetAddedEventArgs> addedSheet = (_, e) =>
        {
            if (e.Header.Origin.ToString() == "Regular") inlineSheet.TrySetResult(e.Header.StyleSheetId);
        };
        var sheetRemoved = Watch<CefSharp.DevTools.CSS.StyleSheetRemovedEventArgs>(tools.CSS, "CSS", "StyleSheetRemoved",
            e => removedSheet != null && e.StyleSheetId == removedSheet ? removedSheet : null,
            (raw, value) => Read(raw, "styleSheetId") == value);
        _ = Watch<CefSharp.DevTools.Runtime.ExecutionContextCreatedEventArgs>(tools.Runtime, "Runtime", "ExecutionContextCreated",
            e => e.Context.Name == world ? e.Context.Id.ToString() : null,
            (raw, value) => Read(raw.GetProperty("context"), "name") == world && Read(raw.GetProperty("context"), "id") == value);
        var contextRemoved = Watch<CefSharp.DevTools.Runtime.ExecutionContextDestroyedEventArgs>(tools.Runtime, "Runtime", "ExecutionContextDestroyed",
            e => childContext != 0 && e.ExecutionContextId == childContext ? e.ExecutionContextId.ToString() : null,
            (raw, value) => Read(raw, "executionContextId") == value);
        var called = Watch<CefSharp.DevTools.Runtime.BindingCalledEventArgs>(tools.Runtime, "Runtime", "BindingCalled",
            e => e.Name == binding && e.Payload == payload ? e.ExecutionContextId.ToString() : null,
            (raw, value) => Read(raw, "name") == binding && Read(raw, "payload") == payload && Read(raw, "executionContextId") == value);
        var console = Watch<CefSharp.DevTools.Runtime.ConsoleAPICalledEventArgs>(tools.Runtime, "Runtime", "ConsoleAPICalled",
            e => e.Args.Count == 1 && e.Args[0].Value?.ToString() == payload ? e.ExecutionContextId.ToString() : null,
            (raw, value) => Read(raw, "type") == "log" && Read(raw, "executionContextId") == value &&
                Read(raw.GetProperty("args")[0], "value") == payload);
        var thrown = Watch<CefSharp.DevTools.Runtime.ExceptionThrownEventArgs>(tools.Runtime, "Runtime", "ExceptionThrown",
            e => e.ExceptionDetails.Exception?.Description?.Contains(exception, StringComparison.Ordinal) == true
                ? e.ExceptionDetails.ExceptionId.ToString() : null,
            (raw, value) => Read(raw.GetProperty("exceptionDetails"), "exceptionId") == value &&
                Read(raw.GetProperty("exceptionDetails").GetProperty("exception"), "description")?.Contains(exception, StringComparison.Ordinal) == true);
        _ = Watch<CefSharp.DevTools.Debugger.ScriptParsedEventArgs>(tools.Debugger, "Debugger", "ScriptParsed",
            e => e.Url == script ? e.ScriptId : null,
            (raw, value) => Read(raw, "url") == script && Read(raw, "scriptId") == value);
        var paused = Watch<CefSharp.DevTools.Debugger.PausedEventArgs>(tools.Debugger, "Debugger", "Paused",
            e => Volatile.Read(ref debugging) == 1 && e.CallFrames.Count > 0 ? e.CallFrames[0].CallFrameId : null,
            (raw, value) => Read(raw.GetProperty("callFrames")[0], "callFrameId") == value);
        var resumed = Watch<EventArgs>(tools.Debugger, "Debugger", "Resumed",
            _ => paused.IsCompletedSuccessfully ? "resumed" : null,
            (raw, _) => raw.ValueKind == JsonValueKind.Object);
        const string profile = "cefsharp-console-profile";
        var profileStarted = Watch<CefSharp.DevTools.Profiler.ConsoleProfileStartedEventArgs>(tools.Profiler, "Profiler", "ConsoleProfileStarted",
            e => e.Title == profile ? e.Id : null,
            (raw, value) => Read(raw, "title") == profile && Read(raw, "id") == value);
        var profileFinished = Watch<CefSharp.DevTools.Profiler.ConsoleProfileFinishedEventArgs>(tools.Profiler, "Profiler", "ConsoleProfileFinished",
            e => e.Title == profile && e.Profile.EndTime > e.Profile.StartTime ? e.Id : null,
            (raw, value) => Read(raw, "title") == profile && Read(raw, "id") == value &&
                raw.GetProperty("profile").GetProperty("nodes").GetArrayLength() > 0);
        var animationCreated = Watch<CefSharp.DevTools.Animation.AnimationCreatedEventArgs>(tools.Animation, "Animation", "AnimationCreated",
            e => e.Id, (raw, value) => Read(raw, "id") == value);
        var animationStarted = Watch<CefSharp.DevTools.Animation.AnimationStartedEventArgs>(tools.Animation, "Animation", "AnimationStarted",
            e => animationCreated.IsCompletedSuccessfully && e.Animation.Id == animationCreated.Result ? e.Animation.Id : null,
            (raw, value) => Read(raw.GetProperty("animation"), "id") == value);
        var animationUpdated = Watch<CefSharp.DevTools.Animation.AnimationUpdatedEventArgs>(tools.Animation, "Animation", "AnimationUpdated",
            e => animationStarted.IsCompletedSuccessfully && e.Animation.Id == animationStarted.Result &&
                e.Animation.Source?.Duration == 1500d ? e.Animation.Id : null,
            (raw, value) => Read(raw.GetProperty("animation"), "id") == value &&
                raw.GetProperty("animation").GetProperty("source").GetProperty("duration").GetDouble() == 1500d);
        var animationCanceled = Watch<CefSharp.DevTools.Animation.AnimationCanceledEventArgs>(tools.Animation, "Animation", "AnimationCanceled",
            e => animationStarted.IsCompletedSuccessfully && e.Id == animationStarted.Result ? e.Id : null,
            (raw, value) => Read(raw, "id") == value);
        static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        static bool Header(string value) => value.StartsWith("{\"snapshot\":", StringComparison.Ordinal) &&
            value.Contains("\"node_fields\"", StringComparison.Ordinal);
        var heapChunk = Watch<CefSharp.DevTools.HeapProfiler.AddHeapSnapshotChunkEventArgs>(tools.HeapProfiler, "HeapProfiler", "AddHeapSnapshotChunk",
            e => Header(e.Chunk) ? Digest(e.Chunk) : null,
            (raw, value) => Read(raw, "chunk") is { } chunk && Header(chunk) && Digest(chunk) == value);
        var heapStats = Watch<CefSharp.DevTools.HeapProfiler.HeapStatsUpdateEventArgs>(tools.HeapProfiler, "HeapProfiler", "HeapStatsUpdate",
            e => e.StatsUpdate.Length > 0 ? string.Join(",", e.StatsUpdate) : null,
            (raw, value) => string.Join(",", raw.GetProperty("statsUpdate").EnumerateArray().Select(number => number.GetInt32())) == value);
        var latestHeapId = Watch<CefSharp.DevTools.HeapProfiler.LastSeenObjectIdEventArgs>(tools.HeapProfiler, "HeapProfiler", "LastSeenObjectId",
            e => e.LastSeenObjectId > 0 && e.Timestamp > 0 ? e.LastSeenObjectId.ToString() : null,
            (raw, value) => Read(raw, "lastSeenObjectId") == value && raw.GetProperty("timestamp").GetDouble() > 0);
        string? mainFrame = null;
        var chooser = Watch<CefSharp.DevTools.Page.FileChooserOpenedEventArgs>(tools.Page, "Page", "FileChooserOpened",
            e => e.FrameId == mainFrame && e.BackendNodeId == chooserBackend && e.Mode.ToString() == "SelectSingle" ? e.BackendNodeId.ToString() : null,
            (raw, value) => Read(raw, "frameId") == mainFrame && Read(raw, "backendNodeId") == value && Read(raw, "mode") == "selectSingle");
        var attached = Watch<CefSharp.DevTools.Page.FrameAttachedEventArgs>(tools.Page, "Page", "FrameAttached",
            e => e.ParentFrameId == mainFrame ? e.FrameId : null,
            (raw, value) => Read(raw, "parentFrameId") == mainFrame && Read(raw, "frameId") == value);
        var detached = Watch<CefSharp.DevTools.Page.FrameDetachedEventArgs>(tools.Page, "Page", "FrameDetached",
            e => attached.IsCompletedSuccessfully && e.FrameId == attached.Result ? e.FrameId : null,
            (raw, value) => Read(raw, "frameId") == value && Read(raw, "reason") == "remove");
        _ = Watch<CefSharp.DevTools.Page.FrameStartedLoadingEventArgs>(tools.Page, "Page", "FrameStartedLoading",
            e => Volatile.Read(ref navigating) == 1 && e.FrameId == mainFrame ? e.FrameId : null,
            (raw, value) => Read(raw, "frameId") == value);
        _ = Watch<CefSharp.DevTools.Page.FrameStoppedLoadingEventArgs>(tools.Page, "Page", "FrameStoppedLoading",
            e => Volatile.Read(ref navigating) == 1 && e.FrameId == mainFrame ? e.FrameId : null,
            (raw, value) => Read(raw, "frameId") == value);
        _ = Watch<CefSharp.DevTools.Page.LifecycleEventEventArgs>(tools.Page, "Page", "LifecycleEvent",
            e => Volatile.Read(ref navigating) == 1 && e.FrameId == mainFrame && e.Name == "load" ? e.FrameId : null,
            (raw, value) => Read(raw, "frameId") == value && Read(raw, "name") == "load");
        var childNavigation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Page.FrameNavigatedEventArgs> childLoaded = (_, e) =>
        {
            if (e.Frame.Url == childPage) childNavigation.TrySetResult(e.Frame.Id);
        };
        var navigation = Watch<CefSharp.DevTools.Page.FrameNavigatedEventArgs>(tools.Page, "Page", "FrameNavigated",
            e => e.Frame.Url == nextPage ? e.Frame.Id : null,
            (raw, value) => Read(raw.GetProperty("frame"), "url") == nextPage && Read(raw.GetProperty("frame"), "id") == value);
        _ = Watch<CefSharp.DevTools.Page.LoadEventFiredEventArgs>(tools.Page, "Page", "LoadEventFired",
            e => Volatile.Read(ref navigating) == 1 && e.Timestamp > 0 ? "load" : null,
            (raw, _) => raw.TryGetProperty("timestamp", out var timestamp) && timestamp.GetDouble() > 0);
        _ = Watch<CefSharp.DevTools.Page.DomContentEventFiredEventArgs>(tools.Page, "Page", "DomContentEventFired",
            e => Volatile.Read(ref navigating) == 1 && e.Timestamp > 0 ? "ready" : null,
            (raw, _) => raw.TryGetProperty("timestamp", out var timestamp) && timestamp.GetDouble() > 0);
        var requested = Watch<CefSharp.DevTools.Network.RequestWillBeSentEventArgs>(tools.Network, "Network", "RequestWillBeSent",
            e => e.Request.Url == nextPage ? e.RequestId : null,
            (raw, value) => Read(raw.GetProperty("request"), "url") == nextPage && Read(raw, "requestId") == value);
        const string blockedUrl = "http://127.0.0.1:49152/blocked";
        var blockedRequest = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CefSharp.DevTools.Network.RequestWillBeSentEventArgs> blocked = (_, e) =>
        {
            if (e.Request.Url == blockedUrl) blockedRequest.TrySetResult(e.RequestId);
        };
        var blockedLoad = Watch<CefSharp.DevTools.Network.LoadingFailedEventArgs>(tools.Network, "Network", "LoadingFailed",
            e => blockedRequest.Task.IsCompletedSuccessfully && e.RequestId == blockedRequest.Task.Result &&
                e.BlockedReason?.ToString() == "Inspector" ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && Read(raw, "blockedReason") == "inspector" && Read(raw, "type") == "Fetch");
        _ = Watch<CefSharp.DevTools.Network.LoadingFinishedEventArgs>(tools.Network, "Network", "LoadingFinished",
            e => requested.IsCompletedSuccessfully && e.RequestId == requested.Result && e.Timestamp > 0 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && raw.GetProperty("timestamp").GetDouble() > 0);
        _ = Watch<CefSharp.DevTools.Network.ResponseReceivedEventArgs>(tools.Network, "Network", "ResponseReceived",
            e => e.Response.Url == nextPage && e.Response.Status == 200 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && Read(raw.GetProperty("response"), "url") == nextPage &&
                raw.GetProperty("response").GetProperty("status").GetInt32() == 200);
        _ = Watch<CefSharp.DevTools.Network.DataReceivedEventArgs>(tools.Network, "Network", "DataReceived",
            e => requested.IsCompletedSuccessfully && e.RequestId == requested.Result && e.DataLength > 0 ? e.RequestId : null,
            (raw, value) => Read(raw, "requestId") == value && raw.GetProperty("dataLength").GetInt32() > 0);

        tools.Page.FrameNavigated += childLoaded;
        tools.Network.RequestWillBeSent += blocked;
        tools.CSS.StyleSheetAdded += addedSheet;
        try
        {
            int pageStart = watches.Count;
            _ = Watch<EventArgs>(tools.CSS, "CSS", "MediaQueryResultChanged",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<EventArgs>(tools.DOM, "DOM", "TopLayerElementsUpdated",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<EventArgs>(tools.HeapProfiler, "HeapProfiler", "ResetProfiles",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<EventArgs>(tools.Runtime, "Runtime", "ExecutionContextsCleared",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<EventArgs>(tools.Network, "Network", "PolicyUpdated",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<CefSharp.DevTools.Runtime.ExceptionRevokedEventArgs>(tools.Runtime, "Runtime", "ExceptionRevoked",
                e => e.ExceptionId.ToString(), (raw, value) => raw.GetProperty("exceptionId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Runtime.InspectRequestedEventArgs>(tools.Runtime, "Runtime", "InspectRequested",
                e => e.Object.ObjectId.ToString(), (raw, value) => raw.GetProperty("object").GetProperty("objectId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.AdoptedStyleSheetsModifiedEventArgs>(tools.DOM, "DOM", "AdoptedStyleSheetsModified",
                e => e.NodeId.ToString(), (raw, value) => raw.GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.ChildNodeCountUpdatedEventArgs>(tools.DOM, "DOM", "ChildNodeCountUpdated",
                e => e.NodeId.ToString(), (raw, value) => raw.GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.PseudoElementAddedEventArgs>(tools.DOM, "DOM", "PseudoElementAdded",
                e => e.PseudoElement.NodeId.ToString(), (raw, value) => raw.GetProperty("pseudoElement").GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.PseudoElementRemovedEventArgs>(tools.DOM, "DOM", "PseudoElementRemoved",
                e => e.PseudoElementId.ToString(), (raw, value) => raw.GetProperty("pseudoElementId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.ScrollableFlagUpdatedEventArgs>(tools.DOM, "DOM", "ScrollableFlagUpdated",
                e => e.NodeId.ToString(), (raw, value) => raw.GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.SetChildNodesEventArgs>(tools.DOM, "DOM", "SetChildNodes",
                e => e.ParentId.ToString(), (raw, value) => raw.GetProperty("parentId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Page.FrameRequestedNavigationEventArgs>(tools.Page, "Page", "FrameRequestedNavigation",
                e => e.FrameId.ToString(), (raw, value) => raw.GetProperty("frameId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Page.FrameSubtreeWillBeDetachedEventArgs>(tools.Page, "Page", "FrameSubtreeWillBeDetached",
                e => e.FrameId.ToString(), (raw, value) => raw.GetProperty("frameId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Preload.RuleSetUpdatedEventArgs>(tools.Preload, "Preload", "RuleSetUpdated",
                e => e.RuleSet.Id.ToString(), (raw, value) => raw.GetProperty("ruleSet").GetProperty("id").ToString() == value);
            _ = Watch<CefSharp.DevTools.Preload.RuleSetRemovedEventArgs>(tools.Preload, "Preload", "RuleSetRemoved",
                e => e.Id.ToString(), (raw, value) => raw.GetProperty("id").ToString() == value);
            _ = Watch<CefSharp.DevTools.Preload.PrefetchStatusUpdatedEventArgs>(tools.Preload, "Preload", "PrefetchStatusUpdated",
                e => e.PipelineId.ToString(), (raw, value) => raw.GetProperty("pipelineId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Preload.PreloadingAttemptSourcesUpdatedEventArgs>(tools.Preload, "Preload", "PreloadingAttemptSourcesUpdated",
                e => e.LoaderId.ToString(), (raw, value) => raw.GetProperty("loaderId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Preload.PreloadEnabledStateUpdatedEventArgs>(tools.Preload, "Preload", "PreloadEnabledStateUpdated",
                e => e.DisabledByPreference.ToString(), (raw, value) => raw.GetProperty("disabledByPreference").ToString() == value);
            _ = Watch<CefSharp.DevTools.PerformanceTimeline.TimelineEventAddedEventArgs>(tools.PerformanceTimeline, "PerformanceTimeline", "TimelineEventAdded",
                e => e.Event.FrameId.ToString(), (raw, value) => raw.GetProperty("event").GetProperty("frameId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Performance.MetricsEventArgs>(tools.Performance, "Performance", "Metrics",
                e => e.Title.ToString(), (raw, value) => raw.GetProperty("title").ToString() == value);
            _ = Watch<CefSharp.DevTools.LayerTree.LayerTreeDidChangeEventArgs>(tools.LayerTree, "LayerTree", "LayerTreeDidChange",
                e => e.Layers[0].LayerId.ToString(), (raw, value) => raw.GetProperty("layers")[0].GetProperty("layerId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Security.VisibleSecurityStateChangedEventArgs>(tools.Security, "Security", "VisibleSecurityStateChanged",
                e => e.VisibleSecurityState.SecurityStateIssueIds[0].ToString(), (raw, value) => raw.GetProperty("visibleSecurityState").GetProperty("securityStateIssueIds")[0].ToString() == value);
            _ = Watch<CefSharp.DevTools.Accessibility.LoadCompleteEventArgs>(tools.Accessibility, "Accessibility", "LoadComplete",
                e => e.Root.NodeId.ToString(), (raw, value) => raw.GetProperty("root").GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Accessibility.NodesUpdatedEventArgs>(tools.Accessibility, "Accessibility", "NodesUpdated",
                e => e.Nodes[0].NodeId.ToString(), (raw, value) => raw.GetProperty("nodes")[0].GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Audits.IssueAddedEventArgs>(tools.Audits, "Audits", "IssueAdded",
                e => e.Issue.Code.ToString(), (raw, value) => raw.GetProperty("issue").GetProperty("code").ToString() == value);
            _ = Watch<CefSharp.DevTools.HeapProfiler.ReportHeapSnapshotProgressEventArgs>(tools.HeapProfiler, "HeapProfiler", "ReportHeapSnapshotProgress",
                e => e.Finished == true ? e.Total.ToString() : null, (raw, value) => Read(raw, "finished") == "True" && Read(raw, "total") == value);
            _ = Watch<CefSharp.DevTools.Log.EntryAddedEventArgs>(tools.Log, "Log", "EntryAdded",
                e => e.Entry.Text.ToString(), (raw, value) => raw.GetProperty("entry").GetProperty("text").ToString() == value);
            _ = Watch<CefSharp.DevTools.Media.PlayerCreatedEventArgs>(tools.Media, "Media", "PlayerCreated",
                e => e.Player.PlayerId.ToString(), (raw, value) => raw.GetProperty("player").GetProperty("playerId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Debugger.ScriptFailedToParseEventArgs>(tools.Debugger, "Debugger", "ScriptFailedToParse",
                e => e.ScriptId.ToString(), (raw, value) => raw.GetProperty("scriptId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.InlineStyleInvalidatedEventArgs>(tools.DOM, "DOM", "InlineStyleInvalidated",
                e => e.NodeIds[0].ToString(), (raw, value) => raw.GetProperty("nodeIds")[0].ToString() == value);
            _ = Watch<EventArgs>(tools.Emulation, "Emulation", "VirtualTimeBudgetExpired",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<CefSharp.DevTools.Media.PlayerErrorsRaisedEventArgs>(tools.Media, "Media", "PlayerErrorsRaised",
                e => e.PlayerId.ToString(), (raw, value) => raw.GetProperty("playerId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Media.PlayerEventsAddedEventArgs>(tools.Media, "Media", "PlayerEventsAdded",
                e => e.PlayerId.ToString(), (raw, value) => raw.GetProperty("playerId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Media.PlayerMessagesLoggedEventArgs>(tools.Media, "Media", "PlayerMessagesLogged",
                e => e.PlayerId.ToString(), (raw, value) => raw.GetProperty("playerId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Media.PlayerPropertiesChangedEventArgs>(tools.Media, "Media", "PlayerPropertiesChanged",
                e => e.PlayerId.ToString(), (raw, value) => raw.GetProperty("playerId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Overlay.InspectNodeRequestedEventArgs>(tools.Overlay, "Overlay", "InspectNodeRequested",
                e => e.BackendNodeId.ToString(), (raw, value) => raw.GetProperty("backendNodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Overlay.NodeHighlightRequestedEventArgs>(tools.Overlay, "Overlay", "NodeHighlightRequested",
                e => e.NodeId.ToString(), (raw, value) => raw.GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Page.DocumentOpenedEventArgs>(tools.Page, "Page", "DocumentOpened",
                e => e.Frame.Id.ToString(), (raw, value) => raw.GetProperty("frame").GetProperty("id").ToString() == value);
            _ = Watch<EventArgs>(tools.Page, "Page", "FrameResized",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<CefSharp.DevTools.Target.AttachedToTargetEventArgs>(tools.Target, "Target", "AttachedToTarget",
                e => e.SessionId.ToString(), (raw, value) => raw.GetProperty("sessionId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Target.DetachedFromTargetEventArgs>(tools.Target, "Target", "DetachedFromTarget",
                e => e.SessionId.ToString(), (raw, value) => raw.GetProperty("sessionId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Target.ReceivedMessageFromTargetEventArgs>(tools.Target, "Target", "ReceivedMessageFromTarget",
                e => e.SessionId.ToString(), (raw, value) => raw.GetProperty("sessionId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Target.TargetDestroyedEventArgs>(tools.Target, "Target", "TargetDestroyed",
                e => e.TargetId.ToString(), (raw, value) => raw.GetProperty("targetId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Target.TargetInfoChangedEventArgs>(tools.Target, "Target", "TargetInfoChanged",
                e => e.TargetInfo.Type == "worker" && e.TargetInfo.Attached ? e.TargetInfo.TargetId : null, (raw, value) => raw.GetProperty("targetInfo").GetProperty("targetId").ToString() == value);
            _ = Watch<CefSharp.DevTools.CSS.ComputedStyleUpdatedEventArgs>(tools.CSS, "CSS", "ComputedStyleUpdated",
                e => e.NodeId.ToString(), (raw, value) => raw.GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.CSS.FontsUpdatedEventArgs>(tools.CSS, "CSS", "FontsUpdated",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<CefSharp.DevTools.CSS.StyleSheetChangedEventArgs>(tools.CSS, "CSS", "StyleSheetChanged",
                e => e.StyleSheetId.ToString(), (raw, value) => raw.GetProperty("styleSheetId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.AffectedByStartingStylesFlagUpdatedEventArgs>(tools.DOM, "DOM", "AffectedByStartingStylesFlagUpdated",
                e => e.NodeId.ToString(), (raw, value) => raw.GetProperty("nodeId").ToString() == value);
            _ = Watch<CefSharp.DevTools.DOM.DistributedNodesUpdatedEventArgs>(tools.DOM, "DOM", "DistributedNodesUpdated",
                e => e.InsertionPointId.ToString(), (raw, value) => raw.GetProperty("insertionPointId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Network.ResourceChangedPriorityEventArgs>(tools.Network, "Network", "ResourceChangedPriority",
                e => e.RequestId.ToString(), (raw, value) => raw.GetProperty("requestId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Preload.PrerenderStatusUpdatedEventArgs>(tools.Preload, "Preload", "PrerenderStatusUpdated",
                e => e.PipelineId.ToString(), (raw, value) => raw.GetProperty("pipelineId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Page.WindowOpenEventArgs>(tools.Page, "Page", "WindowOpen",
                e => e.WindowName.ToString(), (raw, value) => raw.GetProperty("windowName").ToString() == value);
            _ = Watch<CefSharp.DevTools.Page.JavascriptDialogOpeningEventArgs>(tools.Page, "Page", "JavascriptDialogOpening",
                e => e.Message.ToString(), (raw, value) => raw.GetProperty("message").ToString() == value);
            _ = Watch<CefSharp.DevTools.Page.JavascriptDialogClosedEventArgs>(tools.Page, "Page", "JavascriptDialogClosed",
                e => e.FrameId.ToString(), (raw, value) => raw.GetProperty("frameId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Browser.DownloadWillBeginEventArgs>(tools.Browser, "Browser", "DownloadWillBegin",
                e => e.Guid.ToString(), (raw, value) => raw.GetProperty("guid").ToString() == value);
            _ = Watch<CefSharp.DevTools.Browser.DownloadProgressEventArgs>(tools.Browser, "Browser", "DownloadProgress",
                e => e.State.ToString() == "Canceled" ? e.Guid : null,
                (raw, value) => Read(raw, "guid") == value && Read(raw, "state") == "canceled");
            _ = Watch<CefSharp.DevTools.WebMCP.ToolsAddedEventArgs>(tools.WebMCP, "WebMCP", "ToolsAdded",
                e => e.Tools[0].Name.ToString(), (raw, value) => raw.GetProperty("tools")[0].GetProperty("name").ToString() == value);
            _ = Watch<CefSharp.DevTools.WebMCP.ToolsRemovedEventArgs>(tools.WebMCP, "WebMCP", "ToolsRemoved",
                e => e.Tools[0].Name.ToString(), (raw, value) => raw.GetProperty("tools")[0].GetProperty("name").ToString() == value);
            _ = Watch<CefSharp.DevTools.WebMCP.ToolInvokedEventArgs>(tools.WebMCP, "WebMCP", "ToolInvoked",
                e => e.InvocationId.ToString(), (raw, value) => raw.GetProperty("invocationId").ToString() == value);
            var toolResponse = Watch<CefSharp.DevTools.WebMCP.ToolRespondedEventArgs>(tools.WebMCP, "WebMCP", "ToolResponded",
                e => e.InvocationId.ToString(), (raw, value) => raw.GetProperty("invocationId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Overlay.ScreenshotRequestedEventArgs>(tools.Overlay, "Overlay", "ScreenshotRequested",
                e => e.Viewport.Width.ToString(), (raw, value) => raw.GetProperty("viewport").GetProperty("width").ToString() == value);
            _ = Watch<EventArgs>(tools.Overlay, "Overlay", "InspectModeCanceled",
                e => "delivered", (raw, value) => !raw.EnumerateObject().Any());
            _ = Watch<CefSharp.DevTools.Network.WebTransportCreatedEventArgs>(tools.Network, "Network", "WebTransportCreated",
                e => e.TransportId.ToString(), (raw, value) => raw.GetProperty("transportId").ToString() == value);
            _ = Watch<Network.WebTransportConnectionEstablishedEventArgs>(tools.Network, "Network", "WebTransportConnectionEstablished",
                e => e.TransportId, (raw, value) => Read(raw, "transportId") == value);
            _ = Watch<CefSharp.DevTools.Network.WebTransportClosedEventArgs>(tools.Network, "Network", "WebTransportClosed",
                e => e.TransportId.ToString(), (raw, value) => raw.GetProperty("transportId").ToString() == value);
            var filled = Watch<CefSharp.DevTools.Autofill.AddressFormFilledEventArgs>(tools.Autofill, "Autofill", "AddressFormFilled",
                e => e.FilledFields.Single(f => f.Id == "home").FieldId.ToString(),
                (raw, value) => raw.GetProperty("filledFields")[0].GetProperty("fieldId").ToString() == value);
            _ = Watch<CefSharp.DevTools.Input.DragInterceptedEventArgs>(tools.Input, "Input", "DragIntercepted",
                e => e.Data.DragOperationsMask.ToString(),
                (raw, value) => Read(raw.GetProperty("data"), "dragOperationsMask") == value);
            _ = Watch<CefSharp.DevTools.Cast.SinksUpdatedEventArgs>(tools.Cast, "Cast", "SinksUpdated",
                e => e.Sinks.Count.ToString(), (raw, value) => raw.GetProperty("sinks").GetArrayLength().ToString() == value);
            _ = Watch<Network.RequestServedFromCacheEventArgs>(tools.Network, "Network", "RequestServedFromCache",
                e => e.RequestId, (raw, value) => Read(raw, "requestId") == value);
            _ = Watch<Page.BackForwardCacheNotUsedEventArgs>(tools.Page, "Page", "BackForwardCacheNotUsed",
                e => e.LoaderId, (raw, value) => Read(raw, "loaderId") == value);
            _ = Watch<Network.WebSocketFrameErrorEventArgs>(tools.Network, "Network", "WebSocketFrameError",
                e => e.RequestId, (raw, value) => Read(raw, "requestId") == value);
            var endpoint = Watch<Network.ReportingApiEndpointsChangedForOriginEventArgs>(tools.Network, "Network",
                "ReportingApiEndpointsChangedForOrigin", e => e.Origin, (raw, value) => Read(raw, "origin") == value);
            var reportAdded = Watch<Network.ReportingApiReportAddedEventArgs>(tools.Network, "Network", "ReportingApiReportAdded",
                e => e.Report.Id, (raw, value) => Read(raw.GetProperty("report"), "id") == value);
            var reportUpdated = Watch<Network.ReportingApiReportUpdatedEventArgs>(tools.Network, "Network", "ReportingApiReportUpdated",
                e => e.Report.CompletedAttempts > 0 ? e.Report.Id : null,
                (raw, value) => Read(raw.GetProperty("report"), "id") == value &&
                    raw.GetProperty("report").GetProperty("completedAttempts").GetInt32() > 0);
            var earlyHints = Watch<Network.ResponseReceivedEarlyHintsEventArgs>(tools.Network, "Network",
                "ResponseReceivedEarlyHints", e => e.RequestId, (raw, value) => Read(raw, "requestId") == value);
            var locked = Watch<CefSharp.DevTools.Emulation.ScreenOrientationLockChangedEventArgs>(tools.Emulation, "Emulation",
                "ScreenOrientationLockChanged", e => e.Locked ? e.Orientation.Angle.ToString() : null,
                (raw, value) => raw.GetProperty("locked").GetBoolean() && Read(raw.GetProperty("orientation"), "angle") == value);
            var tokenOperation = Watch<Network.TrustTokenOperationDoneEventArgs>(tools.Network, "Network",
                "TrustTokenOperationDone", e => e.RequestId, (raw, value) => Read(raw, "requestId") == value);
            int pageEnd = watches.Count;
            await tools.Cast.EnableAsync().WaitAsync(Timeout);
            await tools.Network.SetCacheDisabledAsync(false).WaitAsync(Timeout);
            await tools.LayerTree.EnableAsync().WaitAsync(Timeout);
            await tools.Audits.EnableAsync().WaitAsync(Timeout);
            await tools.Media.EnableAsync().WaitAsync(Timeout);
            await tools.Performance.EnableAsync().WaitAsync(Timeout);
            await tools.Preload.EnableAsync().WaitAsync(Timeout);
            await tools.Security.EnableAsync().WaitAsync(Timeout);
            await tools.Log.EnableAsync().WaitAsync(Timeout);
            await tools.Accessibility.EnableAsync().WaitAsync(Timeout);
            await tools.PerformanceTimeline.EnableAsync(["largest-contentful-paint"]).WaitAsync(Timeout);
            await tools.DOM.EnableAsync().WaitAsync(Timeout);
            await tools.CSS.EnableAsync().WaitAsync(Timeout);
            await tools.Page.EnableAsync().WaitAsync(Timeout);
            await tools.Page.SetLifecycleEventsEnabledAsync(true).WaitAsync(Timeout);
            await tools.Runtime.EnableAsync().WaitAsync(Timeout);
            await tools.Debugger.EnableAsync().WaitAsync(Timeout);
            await tools.Network.EnableAsync().WaitAsync(Timeout);
            await tools.Profiler.EnableAsync().WaitAsync(Timeout);
            var profiled = await view.EvaluateScriptAsync($$"""
                console.profile('{{profile}}');
                const deadline = performance.now() + 25;
                while (performance.now() < deadline) {}
                console.profileEnd('{{profile}}');
                true;
                """).WaitAsync(Timeout);
            if (!profiled.Success || profiled.Result is not true ||
                await profileStarted.WaitAsync(Timeout) != await profileFinished.WaitAsync(Timeout))
                throw new InvalidDataException("Console profiling");
            await tools.Animation.EnableAsync().WaitAsync(Timeout);
            var animation = await view.EvaluateScriptAsync("""
                window.animationFixture = document.querySelector('main').animate([{opacity: 0}, {opacity: 1}], {duration: 10000});
                true;
                """).WaitAsync(Timeout);
            if (!animation.Success || animation.Result is not true) throw new InvalidDataException("Animation creation");
            string animationId = await animationStarted.WaitAsync(Timeout);
            var update = await view.EvaluateScriptAsync("window.animationFixture.effect.updateTiming({duration: 1500}); true;").WaitAsync(Timeout);
            if (!update.Success || update.Result is not true || await animationUpdated.WaitAsync(Timeout) != animationId)
                throw new InvalidDataException("Animation update");
            var cancel = await view.EvaluateScriptAsync("window.animationFixture.cancel(); true;").WaitAsync(Timeout);
            if (!cancel.Success || cancel.Result is not true || await animationCanceled.WaitAsync(Timeout) != animationId)
                throw new InvalidDataException("Animation cancellation");

            await tools.HeapProfiler.EnableAsync().WaitAsync(Timeout);
            await tools.HeapProfiler.StartTrackingHeapObjectsAsync(true).WaitAsync(Timeout);
            var allocated = await view.EvaluateScriptAsync("window.heapFixture = Array.from({length: 300}, (_, i) => ({i})); true;").WaitAsync(Timeout);
            if (!allocated.Success || allocated.Result is not true) throw new InvalidDataException("Heap fixture allocation");
            await heapStats.WaitAsync(Timeout);
            await latestHeapId.WaitAsync(Timeout);
            await tools.HeapProfiler.StopTrackingHeapObjectsAsync(reportProgress: true).WaitAsync(Timeout);
            await heapChunk.WaitAsync(Timeout);
            await tools.Network.SetBlockedURLsAsync(urls: [blockedUrl]).WaitAsync(Timeout);
            var refused = await view.EvaluateScriptAsPromiseAsync($"return await fetch('{blockedUrl}').then(() => false, () => true);").WaitAsync(Timeout);
            if (!refused.Success || refused.Result is not true) throw new InvalidDataException("Blocked request");
            try { await blockedLoad.WaitAsync(Timeout); }
            catch (TimeoutException ex)
            {
                throw new InvalidDataException("Blocked request event: " + string.Join(", ", probe.incoming["Network.loadingFailed"]), ex);
            }
            await tools.Runtime.AddBindingAsync(binding).WaitAsync(Timeout);
            var evaluation = await view.EvaluateScriptAsync(
                $"{binding}('{payload}'); console.log('{payload}'); setTimeout(() => {{ throw new Error('{exception}'); }}, 0); true;").WaitAsync(Timeout);
            if (!evaluation.Success || evaluation.Result is not true) throw new InvalidDataException("Runtime events script");
            if (await called.WaitAsync(Timeout) != await console.WaitAsync(Timeout))
                throw new InvalidDataException("Runtime events context");
            await thrown.WaitAsync(Timeout);

            Volatile.Write(ref debugging, 1);
            var suspended = view.EvaluateScriptAsync("debugger; 42;");
            try { await paused.WaitAsync(Timeout); }
            finally { await tools.Debugger.ResumeAsync().WaitAsync(Timeout); }
            await resumed.WaitAsync(Timeout);
            var evaluated = await suspended.WaitAsync(Timeout);
            if (!evaluated.Success || Convert.ToInt32(evaluated.Result) != 42) throw new InvalidDataException("Resumed script");

            var document = (await tools.DOM.GetDocumentAsync(depth: -1).WaitAsync(Timeout)).Root;
            node = (await tools.DOM.QuerySelectorAsync(document.NodeId, "main").WaitAsync(Timeout)).NodeId;
            if (node <= 0) throw new InvalidDataException("Main node");
            await tools.DOM.RequestChildNodesAsync(node).WaitAsync(Timeout);
            await tools.DOM.SetAttributeValueAsync(node, "data-fixture", "value").WaitAsync(Timeout);
            await tools.DOM.RemoveAttributeAsync(node, "data-fixture").WaitAsync(Timeout);
            await attribute.WaitAsync(Timeout);
            var added = await view.EvaluateScriptAsync("""
                const element = document.createElement('span');
                element.textContent = 'before';
                document.querySelector('main').append(element);
                true;
                """).WaitAsync(Timeout);
            if (!added.Success || added.Result is not true) throw new InvalidDataException(added.Message);
            inserted = int.Parse(await child.WaitAsync(Timeout), System.Globalization.CultureInfo.InvariantCulture);
            await tools.DOM.RequestChildNodesAsync(inserted, depth: 1).WaitAsync(Timeout);
            var mutation = await view.EvaluateScriptAsync("document.querySelector('span').firstChild.nodeValue = 'updated text'; true;").WaitAsync(Timeout);
            if (!mutation.Success || mutation.Result is not true) throw new InvalidDataException("Text node mutation");
            await changedText.WaitAsync(Timeout);
            await tools.DOM.RemoveNodeAsync(inserted).WaitAsync(Timeout);
            await removal.WaitAsync(Timeout);
            string frame = (await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout)).FrameTree.Frame.Id;
            mainFrame = frame;

            var prepared = await view.EvaluateScriptAsync("""
                const shadowHost = document.createElement('div');
                shadowHost.id = 'shadow-fixture';
                document.querySelector('main').append(shadowHost);
                const detached = document.createElement('div');
                detached.id = 'shadow-detached-fixture';
                document.querySelector('main').append(detached);
                const chooser = document.createElement('input');
                chooser.id = 'chooser-fixture';
                chooser.type = 'file';
                document.body.append(chooser);
                true;
                """).WaitAsync(Timeout);
            if (!prepared.Success || prepared.Result is not true) throw new InvalidDataException("DOM event fixture setup");
            shadowHost = (await tools.DOM.QuerySelectorAsync(document.NodeId, "#shadow-fixture").WaitAsync(Timeout)).NodeId;
            int chooserNode = (await tools.DOM.QuerySelectorAsync(document.NodeId, "#chooser-fixture").WaitAsync(Timeout)).NodeId;
            chooserBackend = (await tools.DOM.DescribeNodeAsync(nodeId: chooserNode).WaitAsync(Timeout)).Node.BackendNodeId;
            var shadowAdded = await view.EvaluateScriptAsync("document.querySelector('#shadow-fixture').attachShadow({mode:'open'}); true;").WaitAsync(Timeout);
            if (!shadowAdded.Success || shadowAdded.Result is not true || int.Parse(await shadow.WaitAsync(Timeout)) <= 0)
                throw new InvalidDataException("Shadow root attached");
            var shadowWatch = watches.Single(watch => watch.Event.Name == "ShadowRootPushed");
            shadowWatch.Event.RemoveEventHandler(shadowWatch.Target, shadowWatch.Handler);
            detachedShadowHost = (await tools.DOM.QuerySelectorAsync(document.NodeId, "#shadow-detached-fixture").WaitAsync(Timeout)).NodeId;
            var secondShadow = await tools.Runtime.EvaluateAsync("document.querySelector('#shadow-detached-fixture').attachShadow({mode:'open'})").WaitAsync(Timeout);
            bool rawAfterRemoval = probe.incoming["DOM.shadowRootPushed"].Any(json =>
            {
                using var body = JsonDocument.Parse(json);
                return body.RootElement.GetProperty("hostId").GetInt32() == detachedShadowHost;
            });
            if (secondShadow.ExceptionDetails != null || !rawAfterRemoval || Volatile.Read(ref shadowDeliveriesAfterRemoval) != 0)
                throw new InvalidDataException("Shadow root event unsubscription");
            await tools.Page.SetInterceptFileChooserDialogAsync(true).WaitAsync(Timeout);
            try
            {
                var opened = await tools.Runtime.EvaluateAsync("document.querySelector('#chooser-fixture').click()", userGesture: true).WaitAsync(Timeout);
                if (opened.ExceptionDetails != null || await chooser.WaitAsync(Timeout) != chooserBackend.ToString())
                    throw new InvalidDataException("Intercepted file chooser");
            }
            finally { await tools.Page.SetInterceptFileChooserDialogAsync(false).WaitAsync(Timeout); }

            var addFrame = await view.EvaluateScriptAsync(
                $"const child = document.createElement('iframe'); child.id = 'child-fixture'; child.src = '{childPage}'; document.body.append(child); true;").WaitAsync(Timeout);
            if (!addFrame.Success || addFrame.Result is not true ||
                await childNavigation.Task.WaitAsync(Timeout) != await attached.WaitAsync(Timeout))
                throw new InvalidDataException("Child frame attached");
            childContext = (await tools.Page.CreateIsolatedWorldAsync(await attached, "child-fixture-world").WaitAsync(Timeout)).ExecutionContextId;
            var removeFrame = await view.EvaluateScriptAsync("document.querySelector('#child-fixture').remove(); true;").WaitAsync(Timeout);
            if (!removeFrame.Success || removeFrame.Result is not true) throw new InvalidDataException("Child frame removal");
            await detached.WaitAsync(Timeout);
            await contextRemoved.WaitAsync(Timeout);
            var cssId = (await tools.CSS.CreateStyleSheetAsync(frame).WaitAsync(Timeout)).StyleSheetId;
            await tools.CSS.SetStyleSheetTextAsync(cssId, "main { color: red; }").WaitAsync(Timeout);
            var style = await view.EvaluateScriptAsync("""
                const sheet = document.createElement('style');
                sheet.id = 'inline-fixture';
                sheet.textContent = 'main { margin: 0 }';
                document.head.append(sheet);
                true;
                """).WaitAsync(Timeout);
            if (!style.Success || style.Result is not true) throw new InvalidDataException("Inline stylesheet creation");
            removedSheet = await inlineSheet.Task.WaitAsync(Timeout);
            var removedStyle = await view.EvaluateScriptAsync("document.querySelector('#inline-fixture').remove(); true;").WaitAsync(Timeout);
            if (!removedStyle.Success || removedStyle.Result is not true || await sheetRemoved.WaitAsync(Timeout) != removedSheet)
                throw new InvalidDataException("Inline stylesheet removal");
            await tools.Page.CreateIsolatedWorldAsync(frame, world).WaitAsync(Timeout);
            var compiled = await tools.Runtime.CompileScriptAsync("42", script, true).WaitAsync(Timeout);
            if (string.IsNullOrEmpty(compiled.ScriptId)) throw new InvalidDataException("Compiled script");
            probe.incoming["DOM.documentUpdated"].Clear();
            probe.incoming["Page.loadEventFired"].Clear();
            probe.incoming["Page.domContentEventFired"].Clear();
            probe.incoming["Page.frameStartedLoading"].Clear();
            probe.incoming["Page.frameStoppedLoading"].Clear();
            probe.incoming["Page.lifecycleEvent"].Clear();
            Volatile.Write(ref navigating, 1);
            view.LoadUrl(nextPage);
            if (await navigation.WaitAsync(Timeout) != frame) throw new InvalidDataException("Main frame navigation");
            await ObserveAudio();
            var records = (await Task.WhenAll(watches.Take(pageStart).Concat(watches.Skip(pageEnd)).Select(w => w.Observe()))).ToList();
            int firstLoopbackWatch = watches.Count;
            var tokensUpdated = Watch<EventArgs>(tools.Storage, "Storage", "PrivateVerificationTokensUpdated",
                _ => "delivered", (raw, _) => !raw.EnumerateObject().Any());
            await tools.Storage.SetPrivateVerificationTokensTrackingAsync(true).WaitAsync(Timeout);
            try
            {
                var tokensCleared = await tools.Storage.ClearPrivateVerificationTokensAsync(origin).WaitAsync(Timeout);
                if (!tokensCleared.Success) throw new InvalidDataException("Clear loopback verification tokens");
                await tokensUpdated.WaitAsync(Timeout);
            }
            finally { await tools.Storage.SetPrivateVerificationTokensTrackingAsync(false).WaitAsync(Timeout); }

            int snapshots = 0;
            var sessions = Watch<Network.DeviceBoundSessionsAddedEventArgs>(tools.Network, "Network", "DeviceBoundSessionsAdded",
                e => Interlocked.Increment(ref snapshots) == 1 ? e.Sessions.Count.ToString() : null,
                (raw, value) => raw.GetProperty("sessions").GetArrayLength().ToString() == value);
            await tools.Network.EnableDeviceBoundSessionsAsync(true).WaitAsync(Timeout);
            if (await sessions.WaitAsync(Timeout) != "0") throw new InvalidDataException("Nonempty fresh session profile");
            var sessionWatch = watches[^1];
            sessionWatch.Event.RemoveEventHandler(sessionWatch.Target, sessionWatch.Handler);
            await tools.Network.EnableDeviceBoundSessionsAsync(false).WaitAsync(Timeout);
            await tools.Network.EnableDeviceBoundSessionsAsync(true).WaitAsync(Timeout);
            var sessionMessages = probe.incoming["Network.deviceBoundSessionsAdded"];
            for (int i = 0; i < 100 && sessionMessages.Count < 2; i++) await Task.Delay(20);
            await tools.Network.EnableDeviceBoundSessionsAsync(false).WaitAsync(Timeout);
            if (sessionMessages.Count != 2 || Volatile.Read(ref snapshots) != 1)
                throw new InvalidDataException("Session snapshot unsubscription");
            // A truncated exchange exercises the browser's error notification without a signing certificate.
            string exchangeUrl = origin + "/truncated.sxg";
            var exchange = Watch<Network.SignedExchangeReceivedEventArgs>(tools.Network, "Network", "SignedExchangeReceived",
                e => e.Info.OuterResponse.Url == exchangeUrl && e.Info.Errors?.Count == 1
                    ? e.RequestId + ":" + e.Info.Errors[0].Message : null,
                (raw, value) => Read(raw, "requestId") + ":" + Read(raw.GetProperty("info").GetProperty("errors")[0], "message") == value);
            if ((await view.LoadUrlAsync(exchangeUrl).WaitAsync(Timeout)).Success) throw new InvalidDataException("Truncated exchange accepted");
            await exchange.WaitAsync(Timeout);
            string address = origin + "/";
            if (!(await view.LoadUrlAsync(address).WaitAsync(Timeout)).Success) throw new InvalidDataException("Loopback navigation");
            frame = (await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout)).FrameTree.Frame.Id;
            await tools.DOMStorage.EnableAsync().WaitAsync(Timeout);
            const string storageKey = "event-fixture";
            bool Local(CefSharp.DevTools.DOMStorage.StorageId id) => id.IsLocalStorage && id.SecurityOrigin == origin;
            bool LocalRaw(JsonElement body)
            {
                var id = body.GetProperty("storageId");
                return id.GetProperty("isLocalStorage").GetBoolean() && Read(id, "securityOrigin") == origin;
            }
            var stored = Watch<CefSharp.DevTools.DOMStorage.DomStorageItemAddedEventArgs>(tools.DOMStorage, "DOMStorage", "DomStorageItemAdded",
                e => Local(e.StorageId) && e.Key == storageKey && e.NewValue == "first" ? e.Key : null,
                (raw, value) => LocalRaw(raw) && Read(raw, "key") == value && Read(raw, "newValue") == "first");
            var updated = Watch<CefSharp.DevTools.DOMStorage.DomStorageItemUpdatedEventArgs>(tools.DOMStorage, "DOMStorage", "DomStorageItemUpdated",
                e => Local(e.StorageId) && e.Key == storageKey && e.OldValue == "first" && e.NewValue == "second" ? e.Key : null,
                (raw, value) => LocalRaw(raw) && Read(raw, "key") == value && Read(raw, "oldValue") == "first" && Read(raw, "newValue") == "second");
            var deleted = Watch<CefSharp.DevTools.DOMStorage.DomStorageItemRemovedEventArgs>(tools.DOMStorage, "DOMStorage", "DomStorageItemRemoved",
                e => Local(e.StorageId) && e.Key == storageKey ? e.Key : null,
                (raw, value) => LocalRaw(raw) && Read(raw, "key") == value);
            var cleared = Watch<CefSharp.DevTools.DOMStorage.DomStorageItemsClearedEventArgs>(tools.DOMStorage, "DOMStorage", "DomStorageItemsCleared",
                e => Local(e.StorageId) ? e.StorageId.SecurityOrigin : null,
                (raw, value) => LocalRaw(raw) && Read(raw.GetProperty("storageId"), "securityOrigin") == value);
            var fragment = Watch<CefSharp.DevTools.Page.NavigatedWithinDocumentEventArgs>(tools.Page, "Page", "NavigatedWithinDocument",
                e => e.FrameId == frame && e.Url == address + "#fixture" && e.NavigationType.ToString() == "Fragment" ? e.FrameId : null,
                (raw, value) => Read(raw, "frameId") == value && Read(raw, "url") == address + "#fixture" && Read(raw, "navigationType") == "fragment");

            var navigated = Watch<CefSharp.DevTools.Page.FrameStartedNavigatingEventArgs>(tools.Page, "Page", "FrameStartedNavigating",
                e => e.FrameId == frame && e.Url == origin + "/navigation-fixture" ? e.LoaderId : null,
                (raw, value) => Read(raw, "frameId") == frame && Read(raw, "url") == origin + "/navigation-fixture" && Read(raw, "loaderId") == value);
            var streamMessage = Watch<CefSharp.DevTools.Network.EventSourceMessageReceivedEventArgs>(tools.Network, "Network", "EventSourceMessageReceived",
                e => e.EventId == "7" && e.EventName == "fixture" && e.Data == "loopback event" ? e.RequestId : null,
                (raw, value) => Read(raw, "requestId") == value && Read(raw, "eventId") == "7" &&
                    Read(raw, "eventName") == "fixture" && Read(raw, "data") == "loopback event");
            var requestExtra = Watch<CefSharp.DevTools.Network.RequestWillBeSentExtraInfoEventArgs>(tools.Network, "Network", "RequestWillBeSentExtraInfo",
                e => e.Headers.TryGetValues("X-Cef-Fixture", out var values) && values.Contains("extra-info") ? e.RequestId : null,
                (raw, value) => Read(raw, "requestId") == value && HeaderValue(raw, "X-Cef-Fixture", "extra-info"));
            var responseExtra = Watch<CefSharp.DevTools.Network.ResponseReceivedExtraInfoEventArgs>(tools.Network, "Network", "ResponseReceivedExtraInfo",
                e => e.StatusCode == 200 && e.Headers.TryGetValues("X-Fixture-Path", out var values) && values.Contains("/payload") ? e.RequestId : null,
                (raw, value) => Read(raw, "requestId") == value && raw.GetProperty("statusCode").GetInt32() == 200 &&
                    HeaderValue(raw, "X-Fixture-Path", "/payload"));
            static bool HeaderValue(JsonElement body, string key, string value) =>
                body.GetProperty("headers").EnumerateObject().Any(header =>
                    header.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && header.Value.GetString() == value);

            async Task RunScript(string code, object expected)
            {
                var result = await view.EvaluateScriptAsPromiseAsync(code).WaitAsync(Timeout);
                if (!result.Success || !Equals(result.Result, expected)) throw new InvalidDataException("Loopback script: " + result.Message);
            }
            await ObserveTimeline();
            async Task ObserveTimeline()
            {
                var visible = Watch<Page.ScreencastVisibilityChangedEventArgs>(tools.Page, "Page", "ScreencastVisibilityChanged",
                    e => e.Visible ? "visible" : null, (raw, _) => raw.GetProperty("visible").GetBoolean());
                var captured = Watch<Page.ScreencastFrameEventArgs>(tools.Page, "Page", "ScreencastFrame",
                    e => e.Metadata.DeviceHeight > 0 && e.Metadata.DeviceWidth > 0
                        ? e.SessionId + ":" + Convert.ToHexString(SHA256.HashData(e.Data)) : null,
                    (raw, value) => value == Read(raw, "sessionId") + ":" +
                        Convert.ToHexString(SHA256.HashData(raw.GetProperty("data").GetBytesFromBase64())));
                await tools.Page.StartScreencastAsync(Page.StartScreencastFormat.Png, null, 160, 120).WaitAsync(Timeout);
                try
                {
                    await RunScript("document.body.style.background = 'orange'; return document.body.style.background;", "orange");
                    var session = await captured.WaitAsync(Timeout);
                    int sessionId = int.Parse(session.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture);
                    await tools.Page.ScreencastFrameAckAsync(sessionId).WaitAsync(Timeout);
                    await visible.WaitAsync(Timeout);
                }
                finally { await tools.Page.StopScreencastAsync().WaitAsync(Timeout); }

                var usage = Watch<Tracing.BufferUsageEventArgs>(tools.Tracing, "Tracing", "BufferUsage",
                    e => e.PercentFull is >= 0 and <= 1 ? e.PercentFull.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : null,
                    (raw, value) => raw.GetProperty("percentFull").GetDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture) == value);
                var collected = Watch<Tracing.DataCollectedEventArgs>(tools.Tracing, "Tracing", "DataCollected",
                    e => e.Value.Any(item => item is JsonElement entry && Read(entry, "name") == "fixture-trace") ? "fixture-trace" : null,
                    (raw, value) => raw.GetProperty("value").EnumerateArray().Any(item => Read(item, "name") == value));
                var finished = Watch<Tracing.TracingCompleteEventArgs>(tools.Tracing, "Tracing", "TracingComplete",
                    e => !e.DataLossOccurred ? "complete" : null, (raw, _) => !raw.GetProperty("dataLossOccurred").GetBoolean());
                await tools.Tracing.StartAsync("blink.user_timing", null, 250).WaitAsync(Timeout);
                try
                {
                    await usage.WaitAsync(Timeout);
                    await RunScript("return performance.mark('fixture-trace').name;", "fixture-trace");
                }
                finally { await tools.Tracing.EndAsync().WaitAsync(Timeout); }
                await finished.WaitAsync(Timeout);
                await collected.WaitAsync(Timeout);
            }
            await ObserveSocket();
            async Task ObserveSocket()
            {
                string url = "ws" + origin[4..] + "/echo";
                bool ForRequest(JsonElement raw, string id) => Read(raw, "requestId") == id;
                var socket = Watch<Network.WebSocketCreatedEventArgs>(tools.Network, "Network", "WebSocketCreated",
                    e => e.Url == url ? e.RequestId : null, ForRequest);
                var opening = Watch<Network.WebSocketWillSendHandshakeRequestEventArgs>(tools.Network, "Network", "WebSocketWillSendHandshakeRequest",
                    e => e.Request.Headers.ContainsKey("Sec-WebSocket-Key") ? e.RequestId : null, ForRequest);
                var accepted = Watch<Network.WebSocketHandshakeResponseReceivedEventArgs>(tools.Network, "Network", "WebSocketHandshakeResponseReceived",
                    e => e.Response.Status == 101 ? e.RequestId : null, ForRequest);
                var sent = Watch<Network.WebSocketFrameSentEventArgs>(tools.Network, "Network", "WebSocketFrameSent",
                    e => e.Response.Opcode == 1 && e.Response.Mask && e.Response.PayloadData == "fixture request" ? e.RequestId : null, ForRequest);
                var received = Watch<Network.WebSocketFrameReceivedEventArgs>(tools.Network, "Network", "WebSocketFrameReceived",
                    e => e.Response.Opcode == 1 && !e.Response.Mask && e.Response.PayloadData == "fixture response" ? e.RequestId : null, ForRequest);
                var closed = Watch<Network.WebSocketClosedEventArgs>(tools.Network, "Network", "WebSocketClosed",
                    e => e.RequestId, ForRequest);
                await RunScript("""
                    return await new Promise((resolve, reject) => {
                        const ws = new WebSocket('ws://' + location.host + '/echo');
                        let received;
                        ws.onopen = () => ws.send('fixture request');
                        ws.onmessage = e => received = e.data;
                        ws.onerror = () => reject(new Error('WebSocket failed'));
                        ws.onclose = e => resolve([received, e.code, e.reason, e.wasClean].join(':'));
                    });
                    """, "fixture response:1000:fixture complete:true");
                var ids = await Task.WhenAll(socket, opening, accepted, sent, received, closed).WaitAsync(Timeout);
                if (ids.Distinct().Count() != 1) throw new InvalidDataException("WebSocket request IDs");
            }
            await ObserveFetch();
            await ObserveStorage();
            const Background.ServiceName sync = Background.ServiceName.BackgroundSync;
            var recording = Watch<Background.RecordingStateChangedEventArgs>(tools.BackgroundService, "BackgroundService", "RecordingStateChanged",
                e => e.IsRecording && e.Service == sync ? "backgroundSync" : null,
                (raw, service) => Read(raw, "service") == service && raw.GetProperty("isRecording").GetBoolean());
            var backgroundEvent = Watch<Background.BackgroundServiceEventReceivedEventArgs>(tools.BackgroundService, "BackgroundService",
                "BackgroundServiceEventReceived", e => e.BackgroundServiceEvent.Service == sync &&
                    e.BackgroundServiceEvent.InstanceId == "fixture-sync" && e.BackgroundServiceEvent.EventName == "Registered sync"
                    ? e.BackgroundServiceEvent.ServiceWorkerRegistrationId : null,
                (raw, id) => Read(raw.GetProperty("backgroundServiceEvent"), "serviceWorkerRegistrationId") == id);
            await tools.BackgroundService.StartObservingAsync(sync).WaitAsync(Timeout);
            try
            {
                await tools.BackgroundService.SetRecordingAsync(true, sync).WaitAsync(Timeout);
                await recording.WaitAsync(Timeout);
                await ObserveWorker();
            }
            finally
            {
                await tools.BackgroundService.SetRecordingAsync(false, sync).WaitAsync(Timeout);
                await tools.BackgroundService.StopObservingAsync(sync).WaitAsync(Timeout);
            }

            async Task ObserveWorker()
            {
                string scope = origin + "/worker/";
                string script = origin + "/worker.js";
                var registered = Watch<Worker.WorkerRegistrationUpdatedEventArgs>(tools.ServiceWorker, "ServiceWorker", "WorkerRegistrationUpdated",
                    e => e.Registrations.SingleOrDefault(r => r.ScopeURL == scope && !r.IsDeleted)?.RegistrationId,
                    (raw, id) => raw.GetProperty("registrations").EnumerateArray().Any(r => Read(r, "registrationId") == id &&
                        Read(r, "scopeURL") == scope && !r.GetProperty("isDeleted").GetBoolean()));
                var activated = Watch<Worker.WorkerVersionUpdatedEventArgs>(tools.ServiceWorker, "ServiceWorker", "WorkerVersionUpdated",
                    e => e.Versions.SingleOrDefault(v => v.ScriptURL == script && v.Status == Worker.ServiceWorkerVersionStatus.Activated &&
                        v.RunningStatus == Worker.ServiceWorkerVersionRunningStatus.Running)?.VersionId,
                    (raw, id) => raw.GetProperty("versions").EnumerateArray().Any(v => Read(v, "versionId") == id &&
                        Read(v, "status") == "activated" && Read(v, "runningStatus") == "running"));
                var error = Watch<Worker.WorkerErrorReportedEventArgs>(tools.ServiceWorker, "ServiceWorker", "WorkerErrorReported",
                    e => e.ErrorMessage.SourceURL == script && e.ErrorMessage.ErrorMessage.Contains("fixture-worker-error")
                        ? e.ErrorMessage.VersionId : null,
                    (raw, id) => Read(raw.GetProperty("errorMessage"), "versionId") == id);
                await tools.ServiceWorker.EnableAsync().WaitAsync(Timeout);
                try
                {
                    await RunScript(LiveStorageProbe.RegisterWorker, scope);
                    var registrationId = await registered.WaitAsync(Timeout);
                    await RunScript("await fixtureRegistration.sync.register('fixture-sync'); return true;", true);
                    if (await backgroundEvent.WaitAsync(Timeout) != registrationId)
                        throw new InvalidDataException("Background sync registration");
                    string version = await activated.WaitAsync(Timeout);
                    await RunScript("fixtureRegistration.active.postMessage('error'); return true;", true);
                    if (await error.WaitAsync(Timeout) != version) throw new InvalidDataException("Worker error version");
                    await RunScript("return await fixtureRegistration.unregister();", true);
                }
                finally { await tools.ServiceWorker.DisableAsync().WaitAsync(Timeout); }
            }


            async Task ObserveStorage()
            {
                string key = origin + "/";
                bool Matches(JsonElement raw, string id) => Read(raw, "origin") == origin &&
                    Read(raw, "storageKey") == key && Read(raw, "bucketId") == id;
                var database = Watch<Storage.IndexedDBListUpdatedEventArgs>(tools.Storage, "Storage", "IndexedDBListUpdated",
                    e => e.StorageKey == key && e.Origin == origin ? e.BucketId : null, Matches);
                var written = Watch<Storage.IndexedDBContentUpdatedEventArgs>(tools.Storage, "Storage", "IndexedDBContentUpdated",
                    e => e.StorageKey == key && e.Origin == origin && e.DatabaseName == "fixture" && e.ObjectStoreName == "items"
                        ? e.BucketId : null, Matches);
                var cache = Watch<Storage.CacheStorageListUpdatedEventArgs>(tools.Storage, "Storage", "CacheStorageListUpdated",
                    e => e.StorageKey == key && e.Origin == origin ? e.BucketId : null, Matches);
                var cached = Watch<Storage.CacheStorageContentUpdatedEventArgs>(tools.Storage, "Storage", "CacheStorageContentUpdated",
                    e => e.StorageKey == key && e.Origin == origin && e.CacheName == "fixture" ? e.BucketId : null, Matches);
                var created = Watch<Storage.StorageBucketCreatedOrUpdatedEventArgs>(tools.Storage, "Storage", "StorageBucketCreatedOrUpdated",
                    e => e.BucketInfo.Bucket.StorageKey == key && e.BucketInfo.Bucket.Name == "fixture" ? e.BucketInfo.Id : null,
                    (raw, id) => Read(raw.GetProperty("bucketInfo"), "id") == id);
                var deletedBucket = Watch<Storage.StorageBucketDeletedEventArgs>(tools.Storage, "Storage", "StorageBucketDeleted",
                    e => e.BucketId, (raw, id) => Read(raw, "bucketId") == id);
                await tools.Storage.SetStorageBucketTrackingAsync(key, true).WaitAsync(Timeout);
                await RunScript("await navigator.storageBuckets.open('fixture'); return true;", true);
                var bucket = await created.WaitAsync(Timeout);
                await tools.Storage.DeleteStorageBucketAsync(new Storage.StorageBucket { StorageKey = key, Name = "fixture" }).WaitAsync(Timeout);
                if (await deletedBucket.WaitAsync(Timeout) != bucket) throw new InvalidDataException("Deleted storage bucket");
                await tools.Storage.SetStorageBucketTrackingAsync(key, false).WaitAsync(Timeout);

                await tools.Storage.TrackIndexedDBForStorageKeyAsync(key).WaitAsync(Timeout);
                await tools.Storage.TrackCacheStorageForStorageKeyAsync(key).WaitAsync(Timeout);
                const string write = """
                    const open = indexedDB.open('fixture', 1);
                    open.onupgradeneeded = () => open.result.createObjectStore('items');
                    const db = await new Promise((resolve, reject) => {
                        open.onsuccess = () => resolve(open.result);
                        open.onerror = () => reject(open.error);
                    });
                    const tx = db.transaction('items', 'readwrite');
                    tx.objectStore('items').put(value, 'key');
                    await new Promise((resolve, reject) => {
                        tx.oncomplete = resolve;
                        tx.onabort = () => reject(tx.error);
                    });
                    db.close();
                    const cache = await caches.open('fixture');
                    await cache.put('/payload', new Response(value));
                    return await (await cache.match('/payload')).text();
                    """;
                await RunScript("const value = 'first';" + write, "first");
                var ids = await Task.WhenAll(database, written, cache, cached).WaitAsync(Timeout);
                if (ids.Distinct().Count() != 1 || ids[0] == bucket) throw new InvalidDataException("Storage bucket identity");
                await tools.Storage.UntrackIndexedDBForStorageKeyAsync(key).WaitAsync(Timeout);
                await tools.Storage.UntrackCacheStorageForStorageKeyAsync(key).WaitAsync(Timeout);
                var queues = probe.incoming.Where(pair => pair.Key.StartsWith("Storage.", StringComparison.Ordinal))
                    .Select(pair => (Queue: pair.Value, Count: pair.Value.Count)).ToList();
                await RunScript("const value = 'second';" + write, "second");
                await RunScript("await caches.delete('fixture'); return (await caches.keys()).length;", 0);
                await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout);
                if (queues.Any(q => q.Queue.Count != q.Count)) throw new InvalidDataException("Storage notification after untracking");
            }

            await RunScript("localStorage.setItem('event-fixture', 'first'); return localStorage.getItem('event-fixture');", "first");
            await stored.WaitAsync(Timeout);
            await RunScript("localStorage.setItem('event-fixture', 'second'); return localStorage.getItem('event-fixture');", "second");
            await updated.WaitAsync(Timeout);
            await RunScript("localStorage.removeItem('event-fixture'); return localStorage.length;", 0);
            await deleted.WaitAsync(Timeout);
            await RunScript("localStorage.setItem('clear-fixture', 'value'); localStorage.clear(); return localStorage.length;", 0);
            await cleared.WaitAsync(Timeout);
            await RunScript("location.hash = 'fixture'; return location.hash;", "#fixture");
            await fragment.WaitAsync(Timeout);

            await RunScript("""
                return await new Promise((resolve, reject) => {
                    const source = new EventSource('/event-stream-fixture');
                    source.addEventListener('fixture', event => { source.close(); resolve(event.data); });
                    source.onerror = () => { source.close(); reject(new Error('EventSource failed')); };
                });
                """, "loopback event");
            await streamMessage.WaitAsync(Timeout);
            await RunScript("return await (await fetch('/payload', {headers: {'X-Cef-Fixture': 'extra-info'}})).text();", "fixture-response");
            if (await requestExtra.WaitAsync(Timeout) != await responseExtra.WaitAsync(Timeout))
                throw new InvalidDataException("Network extra info request ID");
            if (!(await view.LoadUrlAsync(origin + "/navigation-fixture").WaitAsync(Timeout)).Success)
                throw new InvalidDataException("Loopback second navigation");
            var currentFrame = (await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout)).FrameTree.Frame;
            if (await navigated.WaitAsync(Timeout) != currentFrame.LoaderId)
                throw new InvalidDataException("Loopback navigation loader");
            await RunScript("window.addEventListener('unload',()=>{}); return true;", true);
            var back = (await tools.Page.GetNavigationHistoryAsync().WaitAsync(Timeout)).Entries.Last();
            if (!(await view.LoadUrlAsync(origin + "/visit").WaitAsync(Timeout)).Success) throw new InvalidDataException("History visit");
            await tools.Page.NavigateToHistoryEntryAsync(back.Id).WaitAsync(Timeout);
            using (var waitForHistory = new CancellationTokenSource(Timeout))
            {
                while (view.Address != origin + "/navigation-fixture" || view.IsLoading)
                    await Task.Delay(25, waitForHistory.Token);
            }
            if (!(await view.LoadUrlAsync(origin.Replace("127.0.0.1", "localhost") + "/").WaitAsync(Timeout)).Success)
                throw new InvalidDataException("Virtual authenticator origin");
            await ObserveAuthenticator();

            async Task ObserveAuthenticator()
            {
                await tools.WebAuthn.EnableAsync(false).WaitAsync(Timeout);
                var device = await tools.WebAuthn.AddVirtualAuthenticatorAsync(LiveStorageProbe.VirtualAuthenticator()).WaitAsync(Timeout);
                string id = device.AuthenticatorId;
                string? Credential(string authenticator, Auth.Credential credential) =>
                    authenticator == id && credential.RpId == "localhost" && credential.IsResidentCredential
                        ? Convert.ToBase64String(credential.CredentialId) : null;
                bool Match(JsonElement raw, string value) => Read(raw, "authenticatorId") == id &&
                    Read(raw.GetProperty("credential"), "credentialId") == value;
                var added = Watch<Auth.CredentialAddedEventArgs>(tools.WebAuthn, "WebAuthn", "CredentialAdded",
                    e => Credential(e.AuthenticatorId, e.Credential), Match);
                var asserted = Watch<Auth.CredentialAssertedEventArgs>(tools.WebAuthn, "WebAuthn", "CredentialAsserted",
                    e => Credential(e.AuthenticatorId, e.Credential), Match);
                var updatedCredential = Watch<Auth.CredentialUpdatedEventArgs>(tools.WebAuthn, "WebAuthn", "CredentialUpdated",
                    e => Credential(e.AuthenticatorId, e.Credential), Match);
                var deletedCredential = Watch<Auth.CredentialDeletedEventArgs>(tools.WebAuthn, "WebAuthn", "CredentialDeleted",
                    e => e.AuthenticatorId == id ? Convert.ToBase64String(e.CredentialId) : null,
                    (raw, value) => Read(raw, "authenticatorId") == id && Read(raw, "credentialId") == value);
                try
                {
                    await RunScript(LiveStorageProbe.CreateCredential, "public-key");
                    string value = await added.WaitAsync(Timeout);
                    await RunScript("""
                        const credential = await navigator.credentials.get({publicKey: {
                            challenge: crypto.getRandomValues(new Uint8Array(32)),
                            allowCredentials: [{type: 'public-key', id: fixtureId}], userVerification: 'required', timeout: 5000
                        }});
                        return btoa(String.fromCharCode(...new Uint8Array(credential.rawId)));
                        """, value);
                    if (await asserted.WaitAsync(Timeout) != value) throw new InvalidDataException("Credential assertion");
                    await RunScript("""
                        await PublicKeyCredential.signalCurrentUserDetails({
                            rpId: 'localhost', userId: btoa('fixture-user'), name: 'renamed', displayName: 'Renamed'
                        });
                        return true;
                        """, true);
                    if (await updatedCredential.WaitAsync(Timeout) != value) throw new InvalidDataException("Credential update");
                    await RunScript("""
                        const id = btoa(String.fromCharCode(...new Uint8Array(fixtureId)))
                            .replaceAll('+', '-').replaceAll('/', '_').replaceAll('=', '');
                        await PublicKeyCredential.signalUnknownCredential({rpId: 'localhost', credentialId: id});
                        return true;
                        """, true);
                    if (await deletedCredential.WaitAsync(Timeout) != value) throw new InvalidDataException("Credential removal");
                }
                finally
                {
                    await tools.WebAuthn.RemoveVirtualAuthenticatorAsync(id).WaitAsync(Timeout);
                    await tools.WebAuthn.DisableAsync().WaitAsync(Timeout);
                }
            }

            await tools.DOM.GetDocumentAsync(depth: -1, pierce: true).WaitAsync(Timeout);
            await tools.Accessibility.GetFullAXTreeAsync().WaitAsync(Timeout);
            await tools.Runtime.EvaluateAsync("inspect(document.body)", includeCommandLineAPI: true).WaitAsync(Timeout);
            await tools.Runtime.CompileScriptAsync("let =", "failed-fixture.js", false).WaitAsync(Timeout);
            await RunScript("""
                const wait = ms=>new Promise(r=>setTimeout(r,ms));
                console.timeStamp("fixture");
                const rejected = Promise.reject(new Error("fixture-revoked"));
                await wait(100);
                rejected.catch(()=>{});
                const sheet = new CSSStyleSheet();
                sheet.replaceSync('body::after {content:"fixture"}');
                document.adoptedStyleSheets=[sheet];
                const dialog=document.body.appendChild(document.createElement('dialog'));
                dialog.textContent='fixture dialog';dialog.showModal();
                const media=document.body.appendChild(document.createElement('video'));
                media.src='/bad-video';
                const rule=document.createElement('script');
                rule.type='speculationrules';
                rule.textContent=JSON.stringify({prefetch:[{source:'list',urls:['/prefetch-target']}]});
                document.head.append(rule);
                await wait(300);
                rule.remove(); dialog.close(); document.adoptedStyleSheets=[];
                await wait(200);
                return true;
                """, true);
            await tools.Target.SetDiscoverTargetsAsync(true).WaitAsync(Timeout);
            await tools.Target.SetAutoAttachAsync(true, false, false).WaitAsync(Timeout);
            await tools.Overlay.EnableAsync().WaitAsync(Timeout);
            await tools.Overlay.SetInspectModeAsync(CefSharp.DevTools.Overlay.InspectMode.SearchForNode,
                new CefSharp.DevTools.Overlay.HighlightConfig { ShowInfo = true }).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MouseMoved, 20, 20).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MousePressed, 20, 20,
                button: CefSharp.DevTools.Input.MouseButton.Left, clickCount: 1).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MouseReleased, 20, 20,
                button: CefSharp.DevTools.Input.MouseButton.Left, clickCount: 1).WaitAsync(Timeout);
            await tools.Overlay.SetInspectModeAsync(CefSharp.DevTools.Overlay.InspectMode.None, new CefSharp.DevTools.Overlay.HighlightConfig()).WaitAsync(Timeout);
            await tools.Emulation.SetDeviceMetricsOverrideAsync(532, 384, 1, false).WaitAsync(Timeout);
            await RunScript("""
                const wait = ms=>new Promise(r=>setTimeout(r,ms));
                const child = document.body.appendChild(document.createElement('iframe'));
                const doc=child.contentDocument;
                doc.open();doc.write('<p>fixture</p>');doc.close();
                const bad=document.createElement('script'); bad.textContent='let =';document.head.appendChild(bad);
                const host=document.body.appendChild(document.createElement('div'));
                const shadow=host.attachShadow({mode:'open'});shadow.innerHTML='<slot></slot>';
                const styles = document.createElement('style');
                styles.textContent='.fixture { color: blue }';
                document.head.append(styles);
                const worker = new Worker(URL.createObjectURL(new Blob(['self.onmessage = e => postMessage(e.data)'],{type:'text/javascript'})));
                await wait(200);
                host.append('text');
                host.style.color='purple';
                styles.textContent='.fixture {color: green}';
                await wait(500);
                worker.terminate(); child.remove(); host.remove();
                await wait(300);
                return true;
                """, true);
            await tools.DOM.GetDocumentAsync(depth: -1, pierce: true).WaitAsync(Timeout);
            await RunScript("""
                const child=document.createElement("iframe");
                child.src='/navigation-fixture'; document.body.append(child);
                const slotHost=document.body.appendChild(document.createElement('div'));
                slotHost.id='slot-host';
                slotHost.attachShadow({mode:'open'}).innerHTML='<slot></slot>';
                const sheet = document.createElement('style');
                sheet.textContent='@starting-style { div { opacity:0 } } div {transition:opacity 1s}';
                document.head.append(sheet);
                window.hintSheet=sheet;
                return true;
                """, true);
            var domRoot = (await tools.DOM.GetDocumentAsync(depth: -1, pierce: true).WaitAsync(Timeout)).Root;
            var slotHost = await tools.DOM.QuerySelectorAsync(domRoot.NodeId, "#slot-host").WaitAsync(Timeout);
            await tools.CSS.TrackComputedStyleUpdatesForNodeAsync(slotHost.NodeId).WaitAsync(Timeout);
            await RunScript("""
                const wait = ms=>new Promise(r=>setTimeout(r,ms));
                const host=document.querySelector('#slot-host');
                host.append(document.createElement('b'));
                host.style.color='firebrick';
                hintSheet.sheet.insertRule('b {color:blue}');
                const rules = document.createElement('script');
                rules.type='speculationrules';
                rules.textContent=JSON.stringify({prerender:[{source:'list',urls:['/prerender']}]});
                document.head.append(rules);
                await document.fonts.load("16px Arial");
                const font = new FontFace('FixtureFont','local(Arial)');
                document.fonts.add(font); await font.load();
                const image=()=>new Promise(r=>{const img=new Image(); img.onload=img.onerror=r;img.src='/cache.svg';document.body.append(img)});
                await image(); await image();
                await wait(650);
                rules.remove();
                return true;
                """, true);
            await RunScript("""
                window.open('about:blank','fixture-popup','width=128,height=100')?.close();
                alert('fixture dialog');
                return true;
                """, true);
            await tools.WebMCP.EnableAsync().WaitAsync(Timeout);
            await tools.Browser.SetDownloadBehaviorAsync(CefSharp.DevTools.Browser.SetDownloadBehaviorBehavior.Deny,
                eventsEnabled: true).WaitAsync(Timeout);
            await RunScript("""
                const link=document.createElement('a'); link.download='fixture.txt';link.href='/payload';link.click();
                const ctrl=window.toolController=new AbortController();
                (navigator.modelContext ?? document.modelContext).registerTool({
                    name:'fixturetool',description:'Test fixture',inputSchema:{type:'object',properties:{value:{type:'string'}}},
                    execute:async input=>({content:[{type:'text',text:input.value}]})
                }, {signal:ctrl.signal});
                return true;
                """, true);
            var targetFrame = (await tools.Page.GetFrameTreeAsync().WaitAsync(Timeout)).FrameTree.Frame.Id;
            await tools.WebMCP.InvokeToolAsync(targetFrame, "fixturetool", new Dictionary<string, object> { ["value"] = "fixture" })
                .WaitAsync(Timeout);
            await toolResponse.WaitAsync(Timeout);
            await RunScript("toolController.abort(); return true;", true);
            var highlight = new CefSharp.DevTools.Overlay.HighlightConfig { ShowInfo = true };
            await tools.Overlay.SetInspectModeAsync(CefSharp.DevTools.Overlay.InspectMode.CaptureAreaScreenshot, highlight).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MousePressed, 10, 10,
                button: CefSharp.DevTools.Input.MouseButton.Left, buttons: 1, clickCount: 1).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MouseMoved, 140, 100,
                button: CefSharp.DevTools.Input.MouseButton.Left, buttons: 1).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MouseReleased, 140, 100,
                button: CefSharp.DevTools.Input.MouseButton.Left, clickCount: 1).WaitAsync(Timeout);
            await tools.Overlay.SetInspectModeAsync(CefSharp.DevTools.Overlay.InspectMode.SearchForNode, highlight).WaitAsync(Timeout);
            await tools.Input.DispatchKeyEventAsync(CefSharp.DevTools.Input.DispatchKeyEventType.RawKeyDown,
                key:"Escape", code:"Escape", windowsVirtualKeyCode:27).WaitAsync(Timeout);
            await tools.Input.DispatchKeyEventAsync(CefSharp.DevTools.Input.DispatchKeyEventType.KeyUp,
                key:"Escape", code:"Escape", windowsVirtualKeyCode:27).WaitAsync(Timeout);
            await tools.Overlay.SetInspectModeAsync(CefSharp.DevTools.Overlay.InspectMode.None, highlight).WaitAsync(Timeout);
            await ObserveWebTransport(RunScript);
            await tools.Emulation.SetDeviceMetricsOverrideAsync(340, 512, 1, true,
                screenOrientation: new CefSharp.DevTools.Emulation.ScreenOrientation
                {
                    Type = CefSharp.DevTools.Emulation.ScreenOrientationType.PortraitPrimary, Angle = 0
                }, screenOrientationLockEmulation: true).WaitAsync(Timeout);
            if (!(await view.LoadUrlAsync(view.Address + "?lock").WaitAsync(Timeout)).Success)
                throw new InvalidDataException("Orientation fixture");
            await tools.Runtime.EvaluateAsync("document.readyState").WaitAsync(Timeout);
            for (int i = 0; i < 100 && !view.CanExecuteJavascriptInMainFrame; ++i) await Task.Delay(20);
            await RunScript("""
                await screen.orientation.lock('landscape');
                screen.orientation.unlock();
                return true;
                """, true);
            await locked.WaitAsync(Timeout);
            await tools.Emulation.ClearDeviceMetricsOverrideAsync().WaitAsync(Timeout);
            await RunScript("""
                return await fetch('/issue', {privateToken:{version:1, operation:'token-request'}})
                    .then(() => false, error => error.name === 'InvalidStateError');
                """, true);
            await tokenOperation.WaitAsync(Timeout);
            await RunScript("""
                const link = document.createElement('link');
                link.rel='preload';link.as='image';link.href='/cache.svg';
                document.head.appendChild(link);
                await new Promise(r=>setTimeout(r,300));
                const img=new Image(); img.src='/cache.svg'; document.body.append(img);
                await img.decode();
                await new Promise(r=>setTimeout(r,300));
                return true;
                """, true);
            await RunScript("""
                return await new Promise(resolve => {
                    const ws = new WebSocket('ws://' + location.host + '/payload');
                    ws.onerror = () => resolve(true);
                    ws.onopen = () => resolve(false);
                });
                """, true);
            await tools.Autofill.EnableAsync().WaitAsync(Timeout);
            await RunScript("""
                document.body.innerHTML='<form><input id="home" name="home" autocomplete="address-line1"><input id="city" name="city" autocomplete="address-level2"><input name="postal" autocomplete="postal-code"></form><div id="drag" draggable="true" style="position:fixed;top:90px;left:10px;height:50px;width:100px">text</div>';
                document.querySelector('#home').focus();
                await new Promise(r=>setTimeout(r,500));
                return true;
                """, true);
            var formRoot = (await tools.DOM.GetDocumentAsync(depth: -1).WaitAsync(Timeout)).Root;
            var inputId = await tools.DOM.QuerySelectorAsync(formRoot.NodeId, "#home").WaitAsync(Timeout);
            var fieldId = (await tools.DOM.DescribeNodeAsync(nodeId: inputId.NodeId).WaitAsync(Timeout)).Node.BackendNodeId;
            var addressData = new CefSharp.DevTools.Autofill.Address
            {
                Fields = new List<CefSharp.DevTools.Autofill.AddressField>
                {
                    new() {Name = "ADDRESS_HOME_LINE1", Value = "1 Fixture Road"},
                    new() {Name = "ADDRESS_HOME_CITY", Value = "Fixture City"},
                    new() {Name = "ADDRESS_HOME_ZIP", Value = "12345"},
                    new() {Name = "ADDRESS_HOME_COUNTRY", Value = "US"}
                }
            };
            var fill = await tools.Autofill.TriggerAsync(fieldId, targetFrame, address: addressData).WaitAsync(Timeout);
            if (!fill.Success || await filled.WaitAsync(Timeout) != fieldId.ToString())
                throw new InvalidDataException("Autofill backend field");
            await RunScript("return document.querySelector('#home').value + '/' + document.querySelector('#city').value;",
                "1 Fixture Road/Fixture City");
            await tools.Input.SetInterceptDragsAsync(true).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MousePressed, 25, 110,
                button: CefSharp.DevTools.Input.MouseButton.Left, buttons: 1, clickCount: 1).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MouseMoved, 70, 110,
                button: CefSharp.DevTools.Input.MouseButton.Left, buttons: 1).WaitAsync(Timeout);
            await tools.Input.DispatchMouseEventAsync(CefSharp.DevTools.Input.DispatchMouseEventType.MouseReleased, 70, 110,
                button: CefSharp.DevTools.Input.MouseButton.Left, clickCount: 1).WaitAsync(Timeout);
            await tools.Input.CancelDraggingAsync().WaitAsync(Timeout);
            string restore = view.Address;
            await ObserveHttps(view, tools.Network, fixtureKey, Task.CompletedTask, earlyHints);
            var creation = Watch<Network.DeviceBoundSessionEventOccurredEventArgs>(
                tools.Network, "Network", "DeviceBoundSessionEventOccurred",
                e => !e.Succeeded && e.Site == "https://127.0.0.1" &&
                    e.CreationEventDetails?.FetchResult == Network.DeviceBoundSessionFetchResult.InvalidConfigJson
                    ? e.EventId : null,
                (raw, id) => Read(raw, "eventId") == id && !raw.GetProperty("succeeded").GetBoolean() &&
                    Read(raw.GetProperty("creationEventDetails"), "fetchResult") == "InvalidConfigJson");
            await tools.Network.EnableDeviceBoundSessionsAsync(true).WaitAsync(Timeout);
            try
            {
                await ObserveHttps(view, tools.Network, fixtureKey, Task.WhenAll(endpoint, reportAdded, reportUpdated));
                await creation.WaitAsync(Timeout);
            }
            finally { await tools.Network.EnableDeviceBoundSessionsAsync(false).WaitAsync(Timeout); }
            if (!(await view.LoadUrlAsync(restore).WaitAsync(Timeout)).Success) throw new InvalidDataException("Return from report");
            await tools.Emulation.SetVirtualTimePolicyAsync(CefSharp.DevTools.Emulation.VirtualTimePolicy.Advance, 100d).WaitAsync(Timeout);
            records.AddRange(await Task.WhenAll(watches.Skip(pageStart).Take(pageEnd - pageStart).Select(w => w.Observe())));
            records.AddRange(await Task.WhenAll(watches.Skip(firstLoopbackWatch).Select(w => w.Observe())));
            // Exercise renderer recovery only in this probe's disposable OffScreen instance.
            int recoveryStart = watches.Count;
            var stopped = Watch<EventArgs>(tools.Inspector, "Inspector", "TargetCrashed",
                _ => "delivered", (raw, _) => !raw.EnumerateObject().Any());
            var restarted = Watch<EventArgs>(tools.Inspector, "Inspector", "TargetReloadedAfterCrash",
                _ => "delivered", (raw, _) => !raw.EnumerateObject().Any());
            _ = Watch<CefSharp.DevTools.Target.TargetCrashedEventArgs>(tools.Target, "Target", "TargetCrashed",
                e => e.TargetId, (raw, value) => Read(raw, "targetId") == value);
            await tools.Emulation.SetVirtualTimePolicyAsync(CefSharp.DevTools.Emulation.VirtualTimePolicy.Advance).WaitAsync(Timeout);
            await tools.Inspector.EnableAsync().WaitAsync(Timeout);
            using var audit = new LiveProtocolProbe();
            using var capture = await Cef.UIThreadTaskFactory.StartNew(() => browser.GetHost().AddDevToolsMessageObserver(audit));
            var crashRequest = tools.Page.CrashAsync();
            await stopped.WaitAsync(Timeout);
            browser.Reload(true);
            await restarted.WaitAsync(Timeout);
            using var restored = new CancellationTokenSource(Timeout);
            while (!view.CanExecuteJavascriptInMainFrame || view.IsLoading) await Task.Delay(20, restored.Token);
            var recovered = await tools.Runtime.EvaluateAsync("document.title", returnByValue: true).WaitAsync(Timeout);
            if (!Equals(recovered.Result.Value?.ToString(), "Storage"))
                throw new InvalidDataException("Renderer recovery: " + recovered.Result.Value);
            var raw = await audit.NextReplyAsync();
            try
            {
                await crashRequest.WaitAsync(Timeout);
                throw new InvalidDataException("Expected renderer termination response");
            }
            catch (CefSharp.DevTools.DevToolsClientException error) when (error.Response.Code == -32000 &&
                error.Response.MessageId == raw.Id && !raw.Success && raw.Browser == browser.Identifier)
            {
                var owner = tools.Page.GetType();
                var method = owner.GetMethod(nameof(tools.Page.CrashAsync))!;
                recoveryCommand = new
                {
                    type = owner.FullName, method.Name, token = $"0x{method.MetadataToken:x8}",
                    query = "Page.Crash", raw.Browser, raw.Id, raw.Success, raw.Json,
                    decoding = (string?)null, model = (string?)null
                };
            }
            records.AddRange(await Task.WhenAll(watches.Skip(recoveryStart).Select(w => w.Observe())));
            await ObservePageFixtures(records);
            await ObserveChrome(records);

            // A clean renderer exit reports detachment, unlike Page.crash above.
            _ = Watch<CefSharp.DevTools.Inspector.DetachedEventArgs>(tools.Inspector, "Inspector", "Detached",
                e => e.Reason == "Render process gone." ? e.Reason : null,
                (raw, reason) => Read(raw, "reason") == reason);
            await tools.Inspector.EnableAsync().WaitAsync(Timeout);
            detach.Set();
            records.Add(await watches[^1].Observe());
            return records;
        }
        finally
        {
            tools.Page.FrameNavigated -= childLoaded;
            tools.Network.RequestWillBeSent -= blocked;
            tools.CSS.StyleSheetAdded -= addedSheet;
            foreach (var watch in watches) watch.Event.RemoveEventHandler(watch.Target, watch.Handler);
        }
    }
}
#endif
