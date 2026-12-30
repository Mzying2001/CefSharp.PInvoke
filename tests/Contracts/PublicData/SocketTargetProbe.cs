#if LIVE_PROTOCOL
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.Callback;
using CefSharp.DevTools;
using CefSharp.OffScreen;

// An app window has its own CDP target. These observations are deliberately separate
// from the native IBrowserHost observer records in live-events.
internal static class SocketTargetProbe
{
    internal static void Run(string output, string profile)
    {
        string title = TemporaryBrowserProfile.AppTitle(profile);
        string app = Directory.CreateDirectory(Path.Combine(profile, "fixture")).FullName;
        File.WriteAllText(Path.Combine(app, "manifest.json"), JsonSerializer.Serialize(new
        {
            name = title, version = "1.0", manifest_version = 2,
            app = new { background = new { scripts = new[] { "start.js" } } },
            sockets = new { tcp = new { connect = "127.0.0.1:*" }, udp = new { send = "127.0.0.1:*" } }
        }));
        File.WriteAllText(Path.Combine(app, "start.js"),
            "chrome.app.runtime.onLaunched.addListener(()=>{}); chrome.app.window.create('app.html');");
        File.WriteAllText(Path.Combine(app, "app.html"), "<title>Socket fixture</title><script src=close.js></script>");
        File.WriteAllText(Path.Combine(app, "close.js"), "setTimeout(()=>window.close(),30000);");
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = profile, CachePath = Path.Combine(profile, "Default") };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        settings.CefCommandLineArgs["load-extension"] = app;
        settings.CefCommandLineArgs["remote-debugging-port"] = "0";
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        try { File.WriteAllText(output, JsonSerializer.Serialize(Observe(profile, title).GetAwaiter().GetResult())); }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
    }

    private static async Task<object> Observe(string profile, string title)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var page = new ChromiumWebBrowser("about:blank", automaticallyCreateBrowser: false);
        using var info = new WindowInfo();
        info.SetAsPopup(IntPtr.Zero, "Socket fixture");
        info.RuntimeStyle = CefRuntimeStyle.Chrome;
        page.CreateBrowser(info);
        await page.WaitForInitialLoadAsync().WaitAsync(token);
        var browser = page.GetBrowser();
        using var client = new DevToolsClient(browser);
        var network = client.Network;
        var calls = new List<(string Name, string Id, string? Value)>();
        network.DirectTCPSocketCreated += (_, e) => calls.Add(("directTCPSocketCreated", e.Identifier, null));
        network.DirectTCPSocketOpened += (_, e) => calls.Add(("directTCPSocketOpened", e.Identifier, null));
        network.DirectTCPSocketClosed += (_, e) => calls.Add(("directTCPSocketClosed", e.Identifier, null));
        network.DirectTCPSocketAborted += (_, e) => calls.Add(("directTCPSocketAborted", e.Identifier, e.ErrorMessage.ToString()));
        network.DirectTCPSocketChunkSent += (_, e) => calls.Add(("directTCPSocketChunkSent", e.Identifier, Convert.ToBase64String(e.Data)));
        network.DirectTCPSocketChunkReceived += (_, e) => calls.Add(("directTCPSocketChunkReceived", e.Identifier, Convert.ToBase64String(e.Data)));
        network.DirectUDPSocketCreated += (_, e) => calls.Add(("directUDPSocketCreated", e.Identifier, null));
        network.DirectUDPSocketOpened += (_, e) => calls.Add(("directUDPSocketOpened", e.Identifier, null));
        network.DirectUDPSocketClosed += (_, e) => calls.Add(("directUDPSocketClosed", e.Identifier, null));
        network.DirectUDPSocketAborted += (_, e) => calls.Add(("directUDPSocketAborted", e.Identifier, e.ErrorMessage.ToString()));
        network.DirectUDPSocketChunkSent += (_, e) => calls.Add(("directUDPSocketChunkSent", e.Identifier, Convert.ToBase64String(e.Message.Data)));
        network.DirectUDPSocketChunkReceived += (_, e) => calls.Add(("directUDPSocketChunkReceived", e.Identifier, Convert.ToBase64String(e.Message.Data)));

        int port = ushort.Parse(File.ReadLines(Path.Combine(profile, "DevToolsActivePort")).First());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        string? targetId = null;
        while (targetId == null)
        {
            using var list = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", token));
            foreach (var item in list.RootElement.EnumerateArray())
            {
                if (item.GetProperty("type").GetString() == "app" && item.GetProperty("title").GetString() == title &&
                    new Uri(item.GetProperty("url").GetString()!) is { Scheme: "chrome-extension", AbsolutePath: "/app.html" })
                    targetId = item.GetProperty("id").GetString();
            }
            if (targetId == null) await Task.Delay(100, token);
        }
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/devtools/page/{targetId}"), token);
        var observations = new List<object>();
        int command = 0;
        async Task<JsonElement> Send(string method, object parameters)
        {
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new { id = ++command, method, @params = parameters });
            await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, token);
            byte[] buffer = new byte[65536];
            while (true)
            {
                int length = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(length), token);
                    if (part.MessageType != WebSocketMessageType.Text || part.Count == 0) throw new InvalidDataException(method);
                    length += part.Count;
                } while (!part.EndOfMessage);
                using var message = JsonDocument.Parse(buffer.AsMemory(0, length));
                var root = message.RootElement;
                if (root.TryGetProperty("id", out var id))
                {
                    if (id.GetInt32() != command || root.TryGetProperty("error", out _)) throw new InvalidDataException(root.ToString());
                    return root.GetProperty("result").Clone();
                }
                string query = root.GetProperty("method").GetString()!;
                if (!query.StartsWith("Network.direct", StringComparison.Ordinal)) continue;
                var raw = root.GetProperty("params");
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw.GetRawText()), writable: false);
                int before = calls.Count;
                ((IDevToolsMessageObserver)client).OnDevToolsEvent(browser, query, stream);
                if (calls.Count != before + 1 || query != "Network." + calls[^1].Name ||
                    raw.GetProperty("identifier").GetString() != calls[^1].Id) throw new InvalidDataException(query);
                observations.Add(new { query, raw = raw.Clone(), calls[^1].Id, calls[^1].Value });
            }
        }

        await Send("Network.enable", new { reportDirectSocketTraffic = true });
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int tcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        async Task EchoTcp()
        {
            using var peer = await listener.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            var bytes = new byte[3];
            await stream.ReadExactlyAsync(bytes, token);
            await stream.WriteAsync(bytes, token);
        }
        async Task EchoUdp()
        {
            var packet = await udp.ReceiveAsync(token);
            if (!IPAddress.IsLoopback(packet.RemoteEndPoint.Address)) throw new InvalidDataException("UDP endpoint");
            await udp.SendAsync(packet.Buffer, packet.RemoteEndPoint, token);
        }
        async Task Evaluate(string script, string expected)
        {
            var result = await Send("Runtime.evaluate", new { expression = "(async()=>{" + script + "})().catch(e=>e.name)", awaitPromise = true, returnByValue = true });
            if (result.GetProperty("result").GetProperty("value").GetString() != expected) throw new InvalidDataException(result.ToString());
        }
        var echo = Task.WhenAll(EchoTcp(), EchoUdp());
        await Evaluate($$"""
            for (const [socket, udp] of [[new TCPSocket('127.0.0.1', {{tcpPort}}), false],
                [new UDPSocket({remoteAddress:'127.0.0.1',remotePort:{{udpPort}}}), true]]) {
                const {readable,writable}=await socket.opened;
                const reader=readable.getReader(), writer=writable.getWriter();
                const data=new Uint8Array(udp?[4,5,6]:[1,2,3]);
                await writer.write(udp?{data}:data);
                const {value}=await reader.read();
                if ((udp?value.data:value).join()!==data.join()) throw Error('echo');
                reader.releaseLock(); writer.releaseLock(); await socket.close();
            }
            return 'echoed';
            """, "echoed");
        await echo;
        listener.Stop();
        await Evaluate($"await new TCPSocket('127.0.0.1',{tcpPort}).opened", "NetworkError");
        await Evaluate("await new UDPSocket({localAddress:'127.0.0.1'}).opened", "InvalidAccessError");
        await Send("Runtime.evaluate", new { expression = "setTimeout(()=>window.close(),100)" });
        return new { transport = "app-websocket-forwarded", targetId, tcpPort, udpPort, observations };
    }
}
#endif
