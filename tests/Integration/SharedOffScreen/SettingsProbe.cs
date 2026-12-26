using CefSharp;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public static class SettingsProbe
    {
        public delegate Task RunBrowser(string address, RequestContext context, BrowserSettings settings, Func<IWebBrowser, Task> inspect);
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public static async Task<Dictionary<string, object>> VerifyAsync(string url, RunBrowser run)
        {
            var observations = new Dictionary<string, object>();
            async Task Inspect(string path, BrowserSettings settings, Func<IWebBrowser, Task> inspect)
            {
                using var context = new RequestContext();
                using (settings)
                {
                    await run(new Uri(new Uri(url), path).AbsoluteUri, context, settings, inspect);
                }
            }

            int? scale = null;
            async Task<object> Font(int size)
            {
                var settings = new BrowserSettings { DefaultFontSize = size };
                var requested = settings.DefaultFontSize;
                int[] metrics = null;
                int preference = 0, changed = 0;
                await Inspect("/settings-font", settings, async view =>
                {
                    metrics = await Read<int[]>(view, """
                        [document.compatMode === 'CSS1Compat' ? 1 : 0, parseInt(getComputedStyle(sample).fontSize),
                         sample.offsetWidth, control.offsetWidth, Math.round(devicePixelRatio * 100)]
                        """);
                    if (metrics[0] != 1 || metrics[1] != 16 || metrics[2] != metrics[1] * 10 ||
                        metrics[3] != 310 || requested != size)
                        throw new InvalidOperationException("Default font metrics " + string.Join(",", metrics));
                    scale ??= metrics[4];
                    if (scale != metrics[4]) throw new InvalidOperationException("Font scale changed");
                    using var context = view.GetBrowser().GetHost().RequestContext;
                    preference = await Cef.UIThreadTaskFactory.StartNew(() =>
                    {
                        const string key = "webkit.webprefs.default_font_size";
                        var before = context.GetPreference(key);
                        if (!context.SetPreference(key, 27, out var error)) throw new InvalidOperationException(key + error);
                        return (int)before;
                    });
                    if (!(await view.LoadUrlAsync(view.Address + "?preference").WaitAsync(Timeout)).Success)
                        throw new InvalidOperationException("Preference reload");
                    changed = await Read<int>(view, "sample.offsetWidth");
                    if (preference != 16 || changed != 270)
                        throw new InvalidOperationException($"Font preference control {preference}/{changed}");
                });
                return new { requested, metrics, preference, changed };
            }
            observations["DefaultFontSize"] = new[] { await Font(0), await Font(23) };
            return observations;
        }

        private static async Task<T> Read<T>(IWebBrowser view, string expression)
        {
            await BrowserScenario.WaitForScriptContextAsync(view);
            var result = await view.EvaluateScriptAsync("JSON.stringify(" + expression + ")", timeout: Timeout);
            if (!result.Success || result.Result is not string json)
                throw new InvalidOperationException(expression + ": " + result.Message);
            return JsonSerializer.Deserialize<T>(json);
        }
    }
}
