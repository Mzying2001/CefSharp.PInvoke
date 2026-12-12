#nullable enable

using CefSharp;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

internal sealed class JavascriptBindingFixture(string value)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private readonly TaskCompletionSource<bool> bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IJavascriptCallback? saved;

    internal void Configure(IJavascriptObjectRepository repository, string? globalName = null, string[]? origins = null)
    {
        if (globalName != null) { repository.Settings.JavascriptBindingApiGlobalObjectName = globalName; }
        if (origins != null) { repository.Settings.JavascriptBindingApiAllowOrigins = origins; }
        repository.ResolveObject += (_, args) =>
        {
            if (args.ObjectName == "bridge") { repository.Register("bridge", this, isAsync: true, BindingOptions.DefaultBinder); }
        };
        repository.ObjectBoundInJavascript += (_, args) =>
        {
            if (args.ObjectName == "bridge") { bound.TrySetResult(Thread.CurrentThread.IsThreadPoolThread); }
        };
    }

    public async Task<object> RoundTripAsync(Payload input, IJavascriptCallback callback)
    {
        using (callback)
        {
            var response = await callback.ExecuteWithTimeoutAsync(Timeout, input.Count, value).ConfigureAwait(false);
            if (!response.Success) { throw new InvalidOperationException(response.Message); }
            return new Dictionary<string, object?>
            {
                ["callback"] = response.Result,
                ["entries"] = new object?[] { null, input.Count, input.Name },
                ["threadPool"] = Thread.CurrentThread.IsThreadPoolThread
            };
        }
    }

    public string ReadValue() => value;
    public string Fail() => throw new InvalidOperationException("fixture-binding-error");
    public bool Remember(IJavascriptCallback callback)
    {
        Interlocked.Exchange(ref saved, callback)?.Dispose();
        return callback.CanExecute;
    }

    internal IJavascriptCallback TakeCallback() => Interlocked.Exchange(ref saved, null) ??
        throw new InvalidOperationException("The JavaScript fixture did not register a callback.");

    internal async Task<Dictionary<string, object?>> VerifyAsync(Func<string, TimeSpan?, Task<JavascriptResponse>> evaluate,
        string api = "cefSharp", bool pascalCase = false)
    {
        string Member(string name) => api + "." + (pascalCase ? char.ToUpperInvariant(name[0]) + name.Substring(1) : name);
        var result = await evaluate($@"
            const binding = await {Member("bindObjectAsync")}('bridge');
            if (!binding.Success || binding.Count !== 1) throw new Error(binding.Message);
            const data = await bridge.roundTripAsync({{ Count: 42, Name: '测试' }},
                async (count, name) => [count + 1, name, await Promise.resolve(null)]);
            let error;
            try {{ await bridge.fail(); }} catch (reason) {{ error = String(reason); }}
            const remembered = await bridge.remember(value => value);
            const cached = {Member("isObjectCached")}('bridge');
            const deleted = {Member("deleteBoundObject")}('bridge');
            const removed = {Member("removeObjectFromCache")}('bridge');
            const rebound = await {Member("bindObjectAsync")}({{ ignoreCache: true }}, 'bridge');
            return {{ data, error, remembered, cached, deleted, removed, rebound: rebound.Success, value: await bridge.readValue() }};", Timeout);
        if (!result.Success || result.Result is not IDictionary<string, object?> fields)
        {
            throw new InvalidOperationException($"JavaScript binding failed. {result.Message}");
        }
        var data = (IDictionary<string, object?>)fields["data"]!;
        var entries = (IList<object?>)data["entries"]!;
        var callback = (IList<object?>)data["callback"]!;
        if (entries.Count != 3 || entries[0] != null || entries[1] is not 42 || entries[2] is not "测试" ||
            callback.Count != 3 || callback[0] is not 43 || !Equals(callback[1], value) || callback[2] != null ||
            fields["remembered"] is not true || !Equals(fields["value"], value) ||
            fields["cached"] is not true || fields["deleted"] is not true || fields["removed"] is not true || fields["rebound"] is not true ||
            fields["error"] is not string error || !error.Contains("fixture-binding-error") || data["threadPool"] is not true)
        {
            throw new InvalidOperationException("Unexpected method, callback or exception behavior in the JavaScript binding fixture.");
        }
        if (await Task.WhenAny(bound.Task, Task.Delay(Timeout)) != bound.Task || !await bound.Task)
        {
            throw new InvalidOperationException("The binding event did not run on the thread pool.");
        }
        return new Dictionary<string, object?>
        {
            ["callback"] = callback, ["entries"] = entries, ["error"] = fields["error"], ["value"] = value,
            ["boundOnThreadPool"] = true, ["methodOnThreadPool"] = true, ["cacheAndRebind"] = true
        };
    }

    public sealed class Payload
    {
        public int Count { get; set; }
        public string? Name { get; set; }
    }
}
