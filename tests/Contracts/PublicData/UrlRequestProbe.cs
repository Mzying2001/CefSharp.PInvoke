#if LIVE_PROTOCOL
using CefSharp;
using CefSharp.OffScreen;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;

internal static class UrlRequestProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Body = "request fixture";

    private sealed class Client : UrlRequestClient
    {
        public readonly TaskCompletionSource<IUrlRequest> Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly MemoryStream Data = new();
        public long Total;
        protected override void OnDownloadData(IUrlRequest request, Stream data) => data.CopyTo(Data);
        protected override void OnDownloadProgress(IUrlRequest request, long current, long total) => Total = current;
        protected override void OnRequestComplete(IUrlRequest request) => Completed.TrySetResult(request);
    }

    public static void Run(string output)
    {
        try
        {
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using var settings = new CefSettings
            {
                RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N"))
            };
            WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
            if (!Cef.Initialize(settings)) throw new InvalidOperationException("Initialization");
            object records;
            try { records = Observe().GetAwaiter().GetResult(); }
            finally
            {
                try { Cef.WaitForBrowsersToClose(10000); }
                finally { Cef.Shutdown(); }
            }
            File.WriteAllText(output, JsonSerializer.Serialize(records));
        }
        catch (Exception error)
        {
            File.WriteAllText(output + ".error", error.ToString());
            Environment.ExitCode = 1;
        }
    }

    private static async Task Reply(TcpListener socket, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            using var client = await socket.AcceptTcpClientAsync(cancel);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            string? line = await reader.ReadLineAsync(cancel);
            if (line == null) continue;
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancel))) { }
            string header = $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nCache-Control: no-store\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header + Body), cancel);
        }
    }

    private static async Task<List<object>> Observe()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        using var stop = new CancellationTokenSource();
        var server = Reply(socket, stop.Token);
        try
        {
            var url = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}/payload";
            return await Requests(url);
        }
        finally
        {
            stop.Cancel();
            try { await server.WaitAsync(Timeout); }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task<List<object>> Requests(string url)
    {
        var records = new List<object>();
        void Record(MethodBase method) => records.Add(new
        {
            type = method.DeclaringType!.FullName, name = method.Name,
            parameters = method.GetParameters().Select(p => p.ParameterType.Name)
        });
        object? Invoke(MethodBase method, object? target, params object?[] args)
        {
            var value = method is ConstructorInfo ctor ? ctor.Invoke(args) : method.Invoke(target, args);
            Record(method);
            return value;
        }
        using var context = new RequestContext();
        var type = typeof(UrlRequest);
        var runtime = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "CefSharp.Core.Runtime.dll"))
            .GetType("CefSharp.Core.UrlRequest", true)!;
        var release = runtime.GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic |
            BindingFlags.DeclaredOnly, null, [typeof(bool)], null)!;
        var factory = type.Assembly.GetType("CefSharp.Core.ObjectFactory", true)!;
        using var seedRequest = new Request { Url = url, Method = "GET", Flags = UrlRequestFlags.DisableCache };
        var seedClient = new Client();
        using var seedData = seedClient.Data;
        var seed = await Cef.UIThreadTaskFactory.StartNew(() => new UrlRequest(seedRequest, seedClient)).WaitAsync(Timeout);
        try
        {
            await seedClient.Completed.Task.WaitAsync(Timeout);
            await CheckRequests();
            var released = await DropCompleted(true);
            var abandoned = await DropCompleted(false);
            await Cef.UIThreadTaskFactory.StartNew(() => { }).WaitAsync(Timeout);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (released.Short.IsAlive || released.Long.IsAlive || abandoned.Short.IsAlive || !abandoned.Long.IsAlive)
                throw new InvalidDataException($"URL request finalization: {released.Short.IsAlive}/{released.Long.IsAlive}, {abandoned.Short.IsAlive}/{abandoned.Long.IsAlive}");
            GC.Collect();
            if (abandoned.Long.IsAlive) throw new InvalidDataException("Completed URL request retained");
            Record(runtime.GetMethod("Finalize", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!);
        }
        finally { await Cef.UIThreadTaskFactory.StartNew(seed.Dispose).WaitAsync(Timeout); }
        return records;

        async Task<(WeakReference Short, WeakReference Long)> DropCompleted(bool dispose)
        {
            using var request = new Request { Url = url, Method = "GET", Flags = UrlRequestFlags.DisableCache };
            var handler = new Client();
            using var data = handler.Data;
            var target = await Cef.UIThreadTaskFactory.StartNew(() =>
                (IUrlRequest)Activator.CreateInstance(runtime, request, handler)!).WaitAsync(Timeout);
            await handler.Completed.Task.WaitAsync(Timeout);
            await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                if (target.RequestStatus != UrlRequestStatus.Success || target.Response?.StatusCode != 200 ||
                    Encoding.ASCII.GetString(data.ToArray()) != Body)
                    throw new InvalidDataException("URL request prior to collection");
                if (dispose) target.Dispose();
            }).WaitAsync(Timeout);
            return (new WeakReference(target), new WeakReference(target, true));
        }

        async Task CheckRequests()
        {
            foreach (var (owner, mode) in new[] { (type, "constructor"), (runtime, "constructor"),
                (type, "Create"), (factory, "CreateUrlRequest") })
            foreach (bool explicitContext in new[] { false, true })
            {
                using var request = new Request { Url = url, Method = "GET", Flags = UrlRequestFlags.DisableCache };
                var handler = new Client();
                using var data = handler.Data;
                object[] args = explicitContext ? [request, handler, context] : [request, handler];
                int arity = args.Length;
                MethodBase method = mode == "constructor" ? owner.GetConstructors().Single(m => m.GetParameters().Length == arity) :
                    owner.GetMethods().Single(m => m.Name == mode && m.GetParameters().Length == arity);
                var opened = (IUrlRequest)(await Cef.UIThreadTaskFactory.StartNew(() => Invoke(method, mode == "Create" ? seed : null, args)).WaitAsync(Timeout))!;
                try
                {
                    await handler.Completed.Task.WaitAsync(Timeout);
                    await Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        if (opened.RequestStatus != UrlRequestStatus.Success || opened.Response?.StatusCode != 200 ||
                            opened.ResponseWasCached || Encoding.ASCII.GetString(data.ToArray()) != Body || handler.Total != Body.Length)
                            throw new InvalidDataException(owner.Name + " " + mode);
                        if (handler.Completed.Task.Result.RequestStatus != UrlRequestStatus.Success)
                            throw new InvalidDataException("Callback request status");
                        if (opened.GetType() == runtime)
                            foreach (var property in new[] { "RequestStatus", "Response", "ResponseWasCached" })
                                Invoke(runtime.GetProperty(property)!.GetMethod!, opened);
                    }).WaitAsync(Timeout);
                }
                finally
                {
                    await Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        if (opened.GetType() != runtime)
                        {
                            opened.Dispose();
                            return;
                        }

                        if (mode == "constructor" && !explicitContext)
                        {
                            release.Invoke(opened, [true]);
                            records.Add(new
                            {
                                type = runtime.FullName, name = release.Name, parameters = new[] { nameof(Boolean) },
                                statusAfterRelease = ReadReleasedStatus(opened)
                            });
                        }
                        Invoke(runtime.GetMethod("Dispose", Type.EmptyTypes)!, opened);
                    }).WaitAsync(Timeout);
                }
            }
        }
    }

    private static string ReadReleasedStatus(IUrlRequest request)
    {
        try { _ = request.RequestStatus; }
        catch (Exception error) when (error is ObjectDisposedException or NullReferenceException)
        {
            return error.GetType().Name;
        }
        throw new InvalidDataException("The URL request still reports status after disposal.");
    }
}
#endif
