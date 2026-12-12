using CefSharp.DevTools.Page;
using CefSharp;
using CefSharp.OffScreen;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

internal static class PortableBrowserFixture
{
    internal static int Run(string url, string directory, bool inspectProcesses = false) => OffScreenHost.Run(
        Path.Combine(directory, "profile"), Path.Combine(directory, "cef.log"), async () =>
        {
            CefSharpSettings.ConcurrentTaskExecution = true;
            var binding = new JavascriptBindingFixture("portable");
            string origin = new Uri(url).GetLeftPart(UriPartial.Authority);
            var contextHandler = new ResourceFixture.ContextHandler();
            using var firstContext = OffScreenHost.CreateRequestContext(handler: contextHandler);
            using var secondContext = OffScreenHost.CreateRequestContext();
            using var sharedContext = OffScreenHost.CreateSharedRequestContext(firstContext);
            await CookieFixture.SeedAsync(url, firstContext, "first");
            await CookieFixture.SeedAsync(url, secondContext, "second");
            await ResourceFixture.RegisterAsync(url, firstContext, contextHandler);
            var requests = new RequestFixture();
            await using var browser = new ChromiumWebBrowser(string.Empty,
                repository => binding.Configure(repository, origins: new[] { origin }), firstContext) { RequestHandler = requests };
            try
            {
                await browser.LoadAsync(url).WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"Portable browser initialized: {browser.IsBrowserInitialized}. Navigation to '{url}' timed out.", error);
            }
            if (!browser.IsBrowserInitialized || browser.Address != url)
            {
                throw new InvalidOperationException("Portable OffScreen navigation did not complete.");
            }
            var script = await browser.EvaluateScriptAsync("return window.fixtureResult.count;",
                timeout: TimeSpan.FromSeconds(10), useImmediatelyInvokedFuncExpression: true);
            if (!script.Success || script.Result is not 42)
            {
                throw new InvalidOperationException($"Portable OffScreen JavaScript evaluation failed. {script.Message}");
            }
            var promise = await browser.EvaluateScriptAsPromiseAsync("return await Promise.resolve(window.fixtureResult.count);",
                TimeSpan.FromSeconds(10));
            if (!promise.Success || promise.Result is not 42)
            {
                throw new InvalidOperationException($"Portable OffScreen Promise evaluation failed. {promise.Message}");
            }
            var bindingReport = await binding.VerifyAsync(browser.EvaluateScriptAsPromiseAsync);
            using var callback = binding.TakeCallback();
            var retained = await callback.ExecuteAsync("retained");
            if (!retained.Success || retained.Result is not "retained")
            {
                throw new InvalidOperationException("The portable browser did not execute a retained callback.");
            }
            var timeoutResult = await browser.EvaluateScriptAsync("() => new Promise(() => {})", TimeSpan.FromSeconds(5));
            using var endless = (IJavascriptCallback)timeoutResult.Result!;
            var timedOut = endless.ExecuteWithTimeoutAsync(TimeSpan.FromMilliseconds(200));
            try { await timedOut.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (timedOut.IsCanceled) { }
            if (!timedOut.IsCanceled) { throw new InvalidOperationException("The pending callback did not time out."); }

            await File.WriteAllBytesAsync(Path.Combine(directory, "screenshot.png"), await browser.CaptureScreenshotAsync());
            var viewport = new Viewport { X = 12, Y = 8, Width = 64, Height = 40, Scale = 1 };
            await File.WriteAllBytesAsync(Path.Combine(directory, "clip.png"),
                await browser.CaptureScreenshotAsync(CaptureScreenshotFormat.Png, viewport: viewport));

            await browser.LoadAsync(url + "?reload=1");
            if (!browser.Address.EndsWith("?reload=1", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The portable browser did not navigate again.");
            }
            if (callback.CanExecute || endless.CanExecute)
            {
                throw new InvalidOperationException("A callback survived the document that created it.");
            }
            var rebound = await browser.EvaluateScriptAsPromiseAsync(
                "const cached = cefSharp.isObjectCached('bridge'); await cefSharp.bindObjectAsync('bridge'); " +
                "return cached && await bridge.readValue() === 'portable';", TimeSpan.FromSeconds(5));
            if (!rebound.Success || rebound.Result is not true)
            {
                throw new InvalidOperationException($"The portable browser could not bind after navigation. {rebound.Message}");
            }
            if (!browser.JavascriptObjectRepository.UnRegister("bridge") || browser.JavascriptObjectRepository.IsBound("bridge"))
            {
                throw new InvalidOperationException("The managed browser repository did not unregister its binding.");
            }
            var registeredAgain = await browser.EvaluateScriptAsPromiseAsync(
                "await cefSharp.bindObjectAsync({ ignoreCache: true }, 'bridge'); return await bridge.readValue();", TimeSpan.FromSeconds(5));
            if (!registeredAgain.Success || registeredAgain.Result is not "portable")
            {
                throw new InvalidOperationException($"The portable browser did not resolve the unregistered object again. {registeredAgain.Message}");
            }
            if (inspectProcesses)
            {
                var readyPath = Path.Combine(directory, "portable-ready.json");
                await File.WriteAllTextAsync(readyPath + ".tmp", JsonSerializer.Serialize(new
                {
                    processId = Environment.ProcessId,
                    initialUrl = url,
                    finalUrl = browser.Address
                }));
                File.Move(readyPath + ".tmp", readyPath);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (!File.Exists(Path.Combine(directory, "processes-inspected")))
                {
                    await Task.Delay(50, timeout.Token);
                }
            }

            await using var second = new ChromiumWebBrowser(url, repository =>
                repository.Settings.JavascriptBindingApiAllowOrigins = new[] { "https://fixture.invalid" }, secondContext);
            await second.InitialLoad.WaitAsync(TimeSpan.FromSeconds(15));
            var denied = await second.EvaluateScriptAsync("typeof cefSharp + ',' + typeof CefSharp", TimeSpan.FromSeconds(5));
            if (!denied.Success || denied.Result is not "undefined,undefined")
            {
                throw new InvalidOperationException("The binding API was exposed to a denied origin.");
            }
            var cookies = await CookieFixture.VerifyAsync(url, firstContext, secondContext, sharedContext,
                () => browser.EvaluateScriptAsPromiseAsync(CookieFixture.ReadHeader),
                () => second.EvaluateScriptAsPromiseAsync(CookieFixture.ReadHeader));
            await File.WriteAllTextAsync(Path.Combine(directory, "cookies.json"), JsonSerializer.Serialize(cookies));
            var requestReport = await requests.VerifyAsync(code => browser.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)));
            await File.WriteAllTextAsync(Path.Combine(directory, "requests.json"), JsonSerializer.Serialize(requestReport));
            var resources = await requests.Resources.VerifyAsync(
                code => browser.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)),
                () => browser.LoadAsync(url + "?resource-navigation=1"));
            var devTools = await DevToolsFixture.VerifyAsync(
                (method, parameters) => browser.ExecuteDevToolsMethodAsync(method, parameters),
                (method, parameters) => second.ExecuteDevToolsMethodAsync(method, parameters),
                handler => browser.DevToolsEvent += handler, handler => browser.DevToolsEvent -= handler,
                () => browser.LoadAsync(url + "?devtools=first"));
            const string pendingCommand = "{\"expression\":\"new Promise(() => {})\",\"awaitPromise\":true}";
            var timedOutCommand = browser.ExecuteDevToolsMethodAsync("Runtime.evaluate", pendingCommand, TimeSpan.FromMilliseconds(200));
            try { await DevToolsFixture.Wait(timedOutCommand, "DevTools timeout"); }
            catch (OperationCanceledException) when (timedOutCommand.IsCanceled) { }
            DevToolsFixture.Require(timedOutCommand.IsCanceled, "DevTools timeout completes the command");
            var closeCommand = second.ExecuteDevToolsMethodAsync("Runtime.evaluate", pendingCommand);
            await second.ExecuteDevToolsMethodAsync("Page.enable");
            second.RequestHandler = requests;
            await requests.Resources.VerifyCloseAsync(
                code => second.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)), () => second.DisposeAsync().AsTask());
            try { await DevToolsFixture.Wait(closeCommand, "DevTools browser close"); }
            catch (OperationCanceledException) when (closeCommand.IsCanceled) { }
            DevToolsFixture.Require(closeCommand.IsCanceled, "DevTools command is cancelled when the browser closes");
            await File.WriteAllTextAsync(Path.Combine(directory, "devtools.json"),
                JsonSerializer.Serialize(new { devTools, timedOut = true, closeCancelled = true }));
            resources["closeCancelled"] = true;
            await File.WriteAllTextAsync(Path.Combine(directory, "resources.json"), JsonSerializer.Serialize(resources));
            var downloads = new DownloadFixture(url, directory);
            browser.DownloadHandler = downloads;
            var downloadReport = await downloads.VerifyAsync(browser.StartDownloadAsync);
            await downloads.VerifyCloseAsync(browser.StartDownloadAsync, () => browser.DisposeAsync().AsTask());
            await File.WriteAllTextAsync(Path.Combine(directory, "downloads.json"),
                JsonSerializer.Serialize(new { downloadReport, closeReleased = true }));
            await File.WriteAllTextAsync(Path.Combine(directory, "binding.json"), JsonSerializer.Serialize(new
            {
                binding = bindingReport, retained = retained.Result, timedOut = timedOut.IsCanceled,
                navigationInvalidated = !callback.CanExecute, rebound = rebound.Result, originDenied = true
            }));
        }, headless: true, width: 320, height: 240);
}
