using CefSharp;
using CefSharp.Handler;
using CefSharp.DevTools;
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static partial class BrowserScenario
    {
        internal sealed class RendererEvents : RequestHandler
        {
            internal readonly TaskCompletionSource<int> Terminated = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Ready, Document, Browsed;
            internal int Terminations;

            protected override void OnRenderViewReady(IWebBrowser control, IBrowser browser) =>
                Ready = Cef.CurrentlyOnThread(CefThreadIds.TID_UI);

            protected override void OnDocumentAvailableInMainFrame(IWebBrowser control, IBrowser browser) =>
                Document = browser.HasDocument && browser.GetHost() != null && Cef.CurrentlyOnThread(CefThreadIds.TID_UI);

            protected override bool OnBeforeBrowse(IWebBrowser control, IBrowser browser, IFrame frame, IRequest request,
                bool userGesture, bool redirect)
            {
                Browsed = frame.IsMain && request.IsReadOnly && browser.GetHost() != null && Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
                return false;
            }

            protected override void OnRenderProcessTerminated(IWebBrowser control, IBrowser browser, CefTerminationStatus status,
                int errorCode, string errorMessage)
            {
                Interlocked.Increment(ref Terminations);
                Terminated.TrySetResult(Cef.CurrentlyOnThread(CefThreadIds.TID_UI) ? browser.Identifier : -1);
            }
        }

        internal static async Task VerifyRendererAsync(IWebBrowser browser, RendererEvents events, string url, string sandboxOutput = null)
        {
            var timeout = TimeSpan.FromSeconds(10);
            if (!events.Ready || !events.Document || !events.Browsed)
                throw new InvalidOperationException($"Renderer events {events.Ready}/{events.Document}/{events.Browsed}");
            int id = browser.GetBrowser().Identifier;
            bool sandbox = sandboxOutput != null;
            using var tools = sandbox ? null : browser.GetBrowser().GetDevToolsClient();
            if (sandbox)
            {
                // The PID reported inside a renderer namespace cannot identify the child in the runner.
                await File.WriteAllTextAsync(Path.Combine(sandboxOutput, "renderer-ready"), id.ToString());
            }
            else
            {
                var crash = tools.ExecuteDevToolsMethodAsync("Page.crash");
                _ = crash.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            if (await events.Terminated.Task.WaitAsync(TimeSpan.FromSeconds(10)) != id)
                throw new InvalidOperationException("Unexpected renderer termination");

            events.Ready = events.Browsed = events.Document = false;
            var recovery = await browser.LoadUrlAsync(url + "?recovered=1").WaitAsync(timeout);
            if (!recovery.Success || browser.GetBrowser().Identifier != id)
                throw new InvalidOperationException($"Renderer recovery {recovery.ErrorCode} for browser {id}");
            await WaitForScriptContextAsync(browser);
            var result = await browser.EvaluateScriptAsPromiseAsync("""
                const body = await (await fetch('/request-final', {cache:'no-store'})).text();
                return [location.search, 6 * 7, body].join('|');
                """, timeout);
            if (result.Result is not "?recovered=1|42|redirected" || events.Terminations != 1 ||
                !events.Ready || !events.Browsed || !events.Document)
                throw new InvalidOperationException($"Renderer recovery {result.Result} {result.Message} " +
                    $"events={events.Terminations}/{events.Ready}/{events.Browsed}/{events.Document}");
        }

        private sealed class CertificateHandler(string url, string thumbprint, bool accept) : RequestHandler
        {
            internal readonly TaskCompletionSource<bool> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal bool Selected;
            protected override bool OnSelectClientCertificate(IWebBrowser control, IBrowser browser, bool proxy,
                string host, int port, X509Certificate2Collection certificates, ISelectClientCertificateCallback callback)
            {
                if (proxy || host != "127.0.0.1") { return false; }
                if (callback.IsDisposed || port != new Uri(url).Port) { return false; }
                callback.Select(null);
                Selected = callback.IsDisposed;
                ResourceFixture.Repeat(() => callback.Select(null), "select");
                callback.Dispose();
                return true;
            }

            protected override bool OnCertificateError(IWebBrowser control, IBrowser browser, CefErrorCode errorCode,
                string requestUrl, ISslInfo info, IRequestCallback callback)
            {
                if (requestUrl != url || info.X509Certificate?.Thumbprint != thumbprint)
                {
                    Decision.TrySetException(new InvalidOperationException("Wrong peer: " + requestUrl));
                    return false;
                }
                bool valid = info.CertStatus != 0 && errorCode != CefErrorCode.None && Cef.CurrentlyOnThread(CefThreadIds.TID_UI);
                if (accept) { callback.Continue(true); }
                else { callback.Cancel(); }
                Decision.TrySetResult(valid && callback.IsDisposed);
                ResourceFixture.Repeat(callback.Cancel, "certificate");
                callback.Dispose();
                return true;
            }
        }

        internal static async Task VerifyUrlAuthAsync(string url)
        {
            using var context = new RequestContext();
            using var ready = await context.GetCookieManagerAsync();
            foreach (bool allow in new[] { false, true })
            {
                using var request = new Request { Url = new Uri(new Uri(url), "/basic-auth").AbsoluteUri,
                    Method = "GET", Flags = UrlRequestFlags.AllowStoredCredentials | UrlRequestFlags.SkipCache };
                var client = new FrameClient { Authorize = allow };
                using var operation = await Cef.UIThreadTaskFactory.StartNew(() => new UrlRequest(request, client, context));
                string result = await client.Done.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (!client.AuthReleased || client.Completions != 1 || (result == "authenticated") != allow)
                    throw new InvalidOperationException($"Basic auth {allow} {client.AuthReleased} {result}");
            }
        }

        internal static async Task VerifyCertificatesAsync(NetworkProbe.RunBrowser run)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
            // Schannel needs a key container during the handshake.
            using var certificate = new X509Certificate2(generated.Export(X509ContentType.Pfx));
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            var serving = ServeAsync();
            try
            {
                foreach (bool accept in new[] { false, true })
                {
                    string address = $"https://{server.LocalEndpoint}/{accept}";
                    var handler = new CertificateHandler(address, certificate.Thumbprint, accept);
                    // A rejected TLS navigation can leave a pending error page in the old browser.
                    using var context = new RequestContext();
                    await run(context, handler, async browser =>
                    {
                        var load = browser.LoadUrlAsync(address);
                        if (await Task.WhenAny(handler.Decision.Task, load, Task.Delay(5000)) != handler.Decision.Task)
                            throw new InvalidOperationException($"No certificate callback {address} {load.Status} {(load.IsCompletedSuccessfully ? load.Result.ErrorCode : null)}");

                        if (await Task.WhenAny(load, Task.Delay(5000)) != load)
                            throw new InvalidOperationException($"No load after decision {accept} {await handler.Decision.Task}");
                        var result = await load;
                        if (!await handler.Decision.Task.WaitAsync(token) || result.Success != accept || (accept && !handler.Selected))
                            throw new InvalidOperationException($"Certificate decision {accept}: {result.ErrorCode}");
                    });
                }
            }
            finally
            {
                deadline.Cancel();
                try { await serving; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }

            async Task ServeAsync()
            {
                var clients = new System.Collections.Generic.List<Task>();
                try
                {
                    while (true) { clients.Add(RespondAsync(await server.AcceptTcpClientAsync(token))); }
                }
                finally { await Task.WhenAll(clients); }
            }

            async Task RespondAsync(TcpClient socket)
            {
                using (socket)
                {
                    using var stream = new SslStream(socket.GetStream(), false, (_, peer, _, _) => peer == null);
                    try
                    {
                        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, ClientCertificateRequired = true }, token);
                        using var reader = new StreamReader(stream);
                        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray(), token);
                    }
                    catch (IOException) { }
                    catch (AuthenticationException) { }
                }
            }
        }
    }
}
