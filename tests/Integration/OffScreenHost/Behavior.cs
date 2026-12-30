using CefSharp;
using CefSharp.OffScreen;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace OffScreenHost
{
    internal static partial class ControlChecks
    {
        internal static async Task BehaviorAsync(string url, string directory, Func<Task>? inspect = null)
        {
            CefSharpSettings.ConcurrentTaskExecution = true;
            string origin = new Uri(url).GetLeftPart(UriPartial.Authority);
            var binding = new JavascriptBindingFixture("portable");
            var contextHandler = new ResourceFixture.ContextHandler();
            using var firstContext = new RequestContext(contextHandler);
            using var secondContext = new RequestContext(new RequestContextSettings());
            using var sharedContext = new RequestContext(firstContext);
            await CookieFixture.SeedAsync(url, firstContext, "first");
            await CookieFixture.SeedAsync(url, secondContext, "second");
            await ResourceFixture.RegisterAsync(url, firstContext, contextHandler);
            var requests = new RequestFixture(() => Cef.CurrentlyOnThread(CefThreadIds.TID_IO));
            using var browser = new ChromiumWebBrowser(url, requestContext: firstContext, automaticallyCreateBrowser: false)
            {
                RequestHandler = requests, ResourceRequestHandlerFactory = new ResourceFixture.Factory()
            };
            binding.Configure(browser.JavascriptObjectRepository, origins: new[] { origin });
            await StartAsync(browser);
            var bindingReport = await binding.VerifyAsync((code, timeout) => browser.EvaluateScriptAsPromiseAsync(code, timeout));
            using var callback = binding.TakeCallback();
            var retained = await callback.ExecuteAsync("retained");
            if (!retained.Success || retained.Result is not "retained")
            {
                throw new InvalidOperationException("The OffScreen browser did not execute a retained callback.");
            }
            var timeoutResult = await browser.EvaluateScriptAsync("() => new Promise(() => {})", TimeSpan.FromSeconds(5));
            using var endless = (IJavascriptCallback)timeoutResult.Result!;
            var timedOut = endless.ExecuteWithTimeoutAsync(TimeSpan.FromMilliseconds(200));
            try { await timedOut.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (timedOut.IsCanceled) { }
            if (!timedOut.IsCanceled) { throw new InvalidOperationException("The pending callback did not time out."); }

            var navigating = browser.EvaluateScriptAsync("new Promise(() => {})", Timeout);
            await NavigateAsync(browser, url + "?reload=1");
            try { await navigating.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (navigating.IsCanceled) { }
            if (!navigating.IsCanceled) { throw new InvalidOperationException("Navigation left a pending script alive."); }
            if (callback.CanExecute || endless.CanExecute)
            {
                throw new InvalidOperationException("A callback survived the document that created it.");
            }
            var rebound = await browser.EvaluateScriptAsPromiseAsync(
                "const cached = cefSharp.isObjectCached('bridge'); await cefSharp.bindObjectAsync('bridge'); " +
                "return cached && await bridge.readValue() === 'portable';", TimeSpan.FromSeconds(5));
            if (!rebound.Success || rebound.Result is not true)
            {
                throw new InvalidOperationException($"The OffScreen browser could not bind after navigation. {rebound.Message}");
            }
            if (!browser.JavascriptObjectRepository.UnRegister("bridge") || browser.JavascriptObjectRepository.IsBound("bridge"))
            {
                throw new InvalidOperationException("The managed browser repository did not unregister its binding.");
            }
            var registeredAgain = await browser.EvaluateScriptAsPromiseAsync(
                "await cefSharp.bindObjectAsync({ ignoreCache: true }, 'bridge'); return await bridge.readValue();", TimeSpan.FromSeconds(5));
            if (!registeredAgain.Success || registeredAgain.Result is not "portable")
            {
                throw new InvalidOperationException($"The OffScreen browser did not resolve the unregistered object again. {registeredAgain.Message}");
            }
            if (inspect != null) { await inspect(); }
            using var second = new ChromiumWebBrowser(url, requestContext: secondContext, automaticallyCreateBrowser: false);
            second.JavascriptObjectRepository.Settings.JavascriptBindingApiAllowOrigins = new[] { "https://fixture.invalid" };
            await StartAsync(second);
            var denied = await second.EvaluateScriptAsync("typeof cefSharp + ',' + typeof CefSharp", TimeSpan.FromSeconds(5));
            if (!denied.Success || denied.Result is not "undefined,undefined")
            {
                throw new InvalidOperationException("The binding API was exposed to a denied origin.");
            }
            var scripts = await Task.WhenAll(browser.EvaluateScriptAsync("location.search", Timeout),
                second.EvaluateScriptAsync("location.search", Timeout)).WaitAsync(Timeout);
            if (scripts[0].Result is not "?reload=1" || scripts[1].Result is not "")
            {
                throw new InvalidOperationException("Concurrent browser responses crossed identities.");
            }
            // A denied origin has no cefSharp.sendEvalScriptResponse. Return the native Promise directly.
            Task<JavascriptResponse> EvaluateDeniedAsync(string script) =>
                second.EvaluateScriptAsync("(async () => {" + script + "})()", Timeout);
            var cookies = await CookieFixture.VerifyAsync(url, firstContext, secondContext, sharedContext,
                () => browser.EvaluateScriptAsPromiseAsync(CookieFixture.ReadHeader, Timeout),
                () => EvaluateDeniedAsync(CookieFixture.ReadHeader));
            await File.WriteAllTextAsync(Path.Combine(directory, "cookies.json"), JsonSerializer.Serialize(cookies));
            var requestReport = await requests.VerifyAsync(code => browser.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)));
            await File.WriteAllTextAsync(Path.Combine(directory, "requests.json"), JsonSerializer.Serialize(requestReport));
            var resources = await requests.Resources.VerifyAsync(
                code => browser.EvaluateScriptAsPromiseAsync(code, TimeSpan.FromSeconds(10)),
                () => NavigateAsync(browser, url + "?resource-navigation=1"));
            await VerifyToolsAsync(browser, second, requests, EvaluateDeniedAsync, url, directory);
            await VerifyDownloadsAsync(browser, url, directory);
            resources["closeCancelled"] = true;
            await File.WriteAllTextAsync(Path.Combine(directory, "resources.json"), JsonSerializer.Serialize(resources));
            await File.WriteAllTextAsync(Path.Combine(directory, "binding.json"), JsonSerializer.Serialize(new
            {
                binding = bindingReport, retained = retained.Result, timedOut = timedOut.IsCanceled,
                navigationInvalidated = !callback.CanExecute, rebound = rebound.Result, originDenied = true
            }));
        }

        private static async Task StartAsync(ChromiumWebBrowser browser)
        {
            var initial = browser.WaitForInitialLoadAsync();
            browser.CreateBrowser();
            var result = await initial.WaitAsync(Timeout);
            if (!result.Success) { throw new InvalidOperationException($"Initial navigation failed: {result.ErrorCode}."); }
            await SharedOffScreen.BrowserScenario.WaitForScriptContextAsync(browser);
        }

        private static async Task NavigateAsync(ChromiumWebBrowser browser, string url)
        {
            var result = await browser.LoadUrlAsync(url).WaitAsync(Timeout);
            if (!result.Success) { throw new InvalidOperationException($"Navigation failed: {result.ErrorCode}."); }
            await SharedOffScreen.BrowserScenario.WaitForScriptContextAsync(browser);
        }
    }
}
