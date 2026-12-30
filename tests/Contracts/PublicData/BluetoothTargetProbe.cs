#if LIVE_PROTOCOL
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.Callback;
using CefSharp.DevTools;
using CefSharp.OffScreen;

// The page selects the device through CefSharp. Browser-scoped operation events
// arrive over a separate connection and are reported only as forwarded evidence.
internal static class BluetoothTargetProbe
{
    private const string Device = "02:00:00:00:00:01";
    private const string Battery = "0000180f-0000-1000-8000-00805f9b34fb";

    internal static void Run(string output)
    {
        string profile = Directory.CreateTempSubdirectory("cefsharp-bluetooth-").FullName;
        CefSharpSettings.ShutdownOnExit = false;
        Cef.EnableWaitForBrowsersToClose();
        using var settings = new CefSettings { RootCachePath = profile, CachePath = Path.Combine(profile, "Default") };
        WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
        settings.CefCommandLineArgs["remote-debugging-port"] = "0";
        if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
        try
        {
            var records = LiveStorageProbe.WithLoopback(origin => Observe(profile, origin)).GetAwaiter().GetResult();
            File.WriteAllText(output, JsonSerializer.Serialize(new { transport = "browser-websocket-forwarded", records }));
        }
        finally
        {
            try { Cef.WaitForBrowsersToClose(10000); }
            finally { Cef.Shutdown(); }
        }
    }

    private static async Task<List<object>> Observe(string profile, string origin)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var page = new ChromiumWebBrowser(origin + "/", automaticallyCreateBrowser: false);
        using var info = new WindowInfo();
        info.SetAsPopup(IntPtr.Zero, "Bluetooth fixture");
        info.RuntimeStyle = CefRuntimeStyle.Chrome;
        page.CreateBrowser(info);
        if (!(await page.WaitForInitialLoadAsync().WaitAsync(token)).Success)
            throw new InvalidDataException("Bluetooth page navigation");
        var browser = page.GetBrowser();
        using var client = browser.GetDevToolsClient();
        using var forwarded = new DevToolsClient(browser);
        var typed = new List<(string Method, string Id, string Operation)>();
        var events = forwarded.BluetoothEmulation;
        events.GattOperationReceived += (_, e) => typed.Add(("gattOperationReceived", e.Address, e.Type.ToString()));
        events.CharacteristicOperationReceived += (_, e) => typed.Add(("characteristicOperationReceived", e.CharacteristicId, e.Type.ToString()));
        events.DescriptorOperationReceived += (_, e) => typed.Add(("descriptorOperationReceived", e.DescriptorId, e.Type.ToString()));

        var endpoint = File.ReadAllLines(Path.Combine(profile, "DevToolsActivePort"));
        if (endpoint.Length != 2 || !endpoint[1].StartsWith("/devtools/browser/", StringComparison.Ordinal))
            throw new InvalidDataException("Bluetooth browser endpoint");
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{ushort.Parse(endpoint[0])}{endpoint[1]}"), token);
        var records = new List<object>();
        int sequence = 0;
        var pending = new Queue<JsonElement>();
        async Task<JsonElement> Receive()
        {
            using var buffer = new MemoryStream();
            var bytes = new byte[4096];
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(bytes.AsMemory(), token);
                if (part.MessageType != WebSocketMessageType.Text || buffer.Length + part.Count > 65536)
                    throw new InvalidDataException("Bluetooth message");
                buffer.Write(bytes, 0, part.Count);
            } while (!part.EndOfMessage);
            using var message = JsonDocument.Parse(buffer.ToArray());
            return message.RootElement.Clone();
        }
        async Task<JsonElement> Send(string command, object parameters)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                id = ++sequence, method = "BluetoothEmulation." + command, @params = parameters
            });
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
            while (true)
            {
                var message = await Receive();
                if (!message.TryGetProperty("id", out var id))
                {
                    pending.Enqueue(message);
                    continue;
                }
                if (id.GetInt32() != sequence || !message.TryGetProperty("result", out var result))
                    throw new InvalidDataException(message.ToString());
                return result;
            }
        }
        async Task RequireOperation(string name, string field, string identifier, string operation)
        {
            var message = pending.Count > 0 ? pending.Dequeue() : await Receive();
            string method = message.GetProperty("method").GetString()!;
            var raw = message.GetProperty("params");
            if (method != "BluetoothEmulation." + name || raw.GetProperty(field).GetString() != identifier ||
                raw.GetProperty("type").GetString() != operation) throw new InvalidDataException(message.ToString());
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw.GetRawText()), writable: false);
            ((IDevToolsMessageObserver)forwarded).OnDevToolsEvent(browser, method, stream);
            if (typed.Count != records.Count + 1 || typed[^1].Method != name || typed[^1].Id != identifier ||
                !string.Equals(typed[^1].Operation, operation, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(method);
            records.Add(new { method, raw, typed[^1].Id, typed[^1].Operation });
        }

        await Send("enable", new { state = "powered-on", leSupported = true });
        await Send("simulatePreconnectedPeripheral", new
        {
            address = Device, name = "Loopback device", manufacturerData = Array.Empty<object>(), knownServiceUuids = new[] { Battery }
        });
        string serviceId = (await Send("addService", new { address = Device, serviceUuid = Battery })).GetProperty("serviceId").GetString()!;
        string characteristicId = (await Send("addCharacteristic", new
        {
            serviceId, characteristicUuid = "00002a19-0000-1000-8000-00805f9b34fb", properties = new { read = true }
        })).GetProperty("characteristicId").GetString()!;
        string descriptorId = (await Send("addDescriptor", new
        {
            characteristicId, descriptorUuid = "00002901-0000-1000-8000-00805f9b34fb"
        })).GetProperty("descriptorId").GetString()!;

        var prompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DeviceAccess.DeviceRequestPrompted += (_, e) =>
        {
            if (e.Devices.Any(device => device.Id == Device)) prompt.TrySetResult(e.Id);
        };
        await client.DeviceAccess.EnableAsync().WaitAsync(token);
        var started = await client.Runtime.EvaluateAsync("""
            window.batteryRead = (async () => {
                const device = await navigator.bluetooth.requestDevice({
                    filters: [{name:'Loopback device'}], optionalServices:['battery_service']
                });
                const server = await device.gatt.connect();
                const service = await server.getPrimaryService('battery_service');
                const level = await service.getCharacteristic('battery_level');
                const battery = await level.readValue();
                const description = await level.getDescriptor('gatt.characteristic_user_description');
                const label = await description.readValue();
                device.gatt.disconnect();
                return [battery.getUint8(0), label.getUint8(0)].join(',');
            })(); true
            """, userGesture: true).WaitAsync(token);
        if (started.ExceptionDetails != null) throw new InvalidDataException("Bluetooth device request");
        await client.DeviceAccess.SelectPromptAsync(await prompt.Task.WaitAsync(token), Device).WaitAsync(token);
        foreach (string type in new[] { "connection", "discovery" })
        {
            await RequireOperation("gattOperationReceived", "address", Device, type);
            await Send("simulateGATTOperationResponse", new { address = Device, type, code = 0 });
        }
        await RequireOperation("characteristicOperationReceived", "characteristicId", characteristicId, "read");
        await Send("simulateCharacteristicOperationResponse", new { characteristicId, type = "read", code = 0, data = "Tw==" });
        await RequireOperation("descriptorOperationReceived", "descriptorId", descriptorId, "read");
        await Send("simulateDescriptorOperationResponse", new { descriptorId, type = "read", code = 0, data = "QQ==" });
        var result = await client.Runtime.EvaluateAsync("batteryRead", awaitPromise: true).WaitAsync(token);
        if (result.Result.Value?.ToString() != "79,65") throw new InvalidDataException("Bluetooth read values");
        records.Add(new { address = Device, serviceId, characteristicId, descriptorId, values = result.Result.Value });
        await client.DeviceAccess.DisableAsync().WaitAsync(token);
        await Send("disable", new { });
        if (pending.Count != 0) throw new InvalidDataException("Unexpected Bluetooth event");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);
        return records;
    }
}
#endif
