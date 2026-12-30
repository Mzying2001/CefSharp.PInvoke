#if LIVE_PROTOCOL
using System.Reflection;
using System.Text.Json;
using CefSharp;
using CefSharp.OffScreen;
using CefSharp.SchemeHandler;

internal static class FolderDownloadProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string BaseUrl = "fixture://localhost/";

    private sealed class Callback : ICallback
    {
        public int Continued { get; private set; }
        public bool IsDisposed { get; private set; }
        public void Continue() => Continued++;
        public void Cancel() => throw new InvalidDataException("Unexpected cancellation");
        public void Dispose() => IsDisposed = true;
    }

    internal static void Run(string output)
    {
        string root = Path.Combine(Path.GetDirectoryName(output)!, "folder-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string index = Path.Combine(root, "start.html");
        string file = Path.Combine(root, "fixture payload.bin");
        byte[] contents = [1, 3, 7, 0, 255, 42];
        try
        {
            File.WriteAllText(index, "<!doctype html><main>folder fixture</main>");
            File.WriteAllBytes(file, contents);
            var records = new List<object>();
            void Record(MethodBase method)
            {
                var owner = method.DeclaringType!;
                records.Add(new { type = owner.FullName, method.Name, id = $"{owner.Assembly.GetName().Name}/0x{method.MetadataToken:x8}" });
            }
            var factory = new FolderSchemeHandlerFactory(root, "fixture", "localhost", "start.html", FileShare.Read);
            Record(typeof(FolderSchemeHandlerFactory).GetConstructor([typeof(string), typeof(string), typeof(string), typeof(string), typeof(FileShare)])!);
            CefSharpSettings.ShutdownOnExit = false;
            Cef.EnableWaitForBrowsersToClose();
            using var settings = new CefSettings { RootCachePath = Path.Combine(AppContext.BaseDirectory, "profile-" + Guid.NewGuid().ToString("N")) };
            WindowsTestBrowserSettings.Apply(settings.CefCommandLineArgs);
            settings.RegisterScheme(new CefCustomScheme
            {
                SchemeName = "fixture", IsStandard = true, IsSecure = true, IsCorsEnabled = true, SchemeHandlerFactory = factory
            });
            if (!Cef.Initialize(settings)) throw new InvalidOperationException("CEF initialization");
            try { Observe(contents, Record).GetAwaiter().GetResult(); }
            finally
            {
                try { Cef.WaitForBrowsersToClose(10000); }
                finally { Cef.Shutdown(); }
            }
            File.WriteAllText(output, JsonSerializer.Serialize(records));
        }
        finally
        {
            File.Delete(index);
            File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static async Task Observe(byte[] contents, Action<MethodBase> record)
    {
        using var view = new ChromiumWebBrowser(BaseUrl);
        if (!(await view.WaitForInitialLoadAsync().WaitAsync(Timeout)).Success ||
            !(await view.GetSourceAsync().WaitAsync(Timeout)).Contains("<main>folder fixture</main>", StringComparison.Ordinal))
            throw new InvalidDataException("Default scheme document");
        record(typeof(FolderSchemeHandlerFactory).GetMethod("Create", BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(IBrowser), typeof(IFrame), typeof(string), typeof(IRequest)])!);
        const string address = BaseUrl + "fixture%20payload.bin";
        using var frame = view.GetMainFrame();
        var extensions = typeof(WebBrowserExtensionsEx);
        var received = await frame.DownloadUrlAsync(address, UrlRequestFlags.DisableCache).WaitAsync(Timeout);
        if (!contents.SequenceEqual(received)) throw new InvalidDataException("Async download contents");
        record(extensions.GetMethod("DownloadUrlAsync", [typeof(IFrame), typeof(string), typeof(UrlRequestFlags)])!);
        var completion = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        frame.DownloadUrl(address, (request, stream) =>
        {
            try
            {
                if (!Cef.CurrentlyOnThread(CefThreadIds.TID_UI) || request.RequestStatus != UrlRequestStatus.Success ||
                    request.Response?.StatusCode != 200 || stream.Position != 0)
                    throw new InvalidDataException("Download completion");
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                completion.TrySetResult(copy.ToArray());
            }
            catch (Exception e) { completion.TrySetException(e); }
        });
        if (!contents.SequenceEqual(await completion.Task.WaitAsync(Timeout))) throw new InvalidDataException("Callback download contents");
        record(extensions.GetMethod("DownloadUrl", [typeof(IFrame), typeof(string), typeof(Action<IUrlRequest, Stream>)])!);
        var absent = await view.LoadUrlAsync(BaseUrl + "does-not-exist.html").WaitAsync(Timeout);
        if (absent.HttpStatusCode != 404) throw new InvalidDataException("Missing fixture status");

        using var req = new Request { Url = BaseUrl };
        using var current = new ResourceHandler();
        using var callback = new Callback();
        if (current.ProcessRequestAsync(req, callback) != CefReturnValue.Continue || callback.Continued != 0)
            throw new InvalidDataException("Synchronous resource decision");
        record(typeof(ResourceHandler).GetMethod("ProcessRequestAsync", [typeof(IRequest), typeof(ICallback)])!);
        using var legacy = new CefSharp.Lagacy.ResourceHandler();
        var process = legacy.GetType().GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (process.Invoke(legacy, [req, callback]) is not true || callback.Continued != 1)
            throw new InvalidDataException("Legacy resource continuation");
        record(process);
    }
}
#endif
