#nullable enable
using CefSharp.DevTools;
using System;
using System.Threading.Tasks;

internal static class DevToolsFixture
{
    internal static async Task<object> VerifyAsync(Func<string, string?, Task<string>> execute,
        Func<string, string?, Task<string>> executeOther, Action<EventHandler<DevToolsEventArgs>> subscribe,
        Action<EventHandler<DevToolsEventArgs>> unsubscribe, Func<Task> navigate)
    {
        await Wait(execute("Page.enable", null), "Page.enable");
        await Wait(execute("Runtime.enable", null), "Runtime.enable");
        await Wait(executeOther("Runtime.enable", null), "Runtime.enable in the other browser");
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int events = 0;
        void OnEvent(object? sender, DevToolsEventArgs args)
        {
            if (args.EventName == "Page.loadEventFired")
            {
                System.Threading.Interlocked.Increment(ref events);
                loaded.TrySetResult(args.ParametersAsJsonString.Contains("timestamp"));
            }
            else if (args.EventName == "Runtime.consoleAPICalled" && args.ParametersAsJsonString.Contains("fixture-other-devtools"))
            {
                System.Threading.Interlocked.Increment(ref events);
            }
        }

        subscribe(OnEvent);
        try
        {
            string[] values = await Wait(Task.WhenAll(
                execute("Runtime.evaluate", "{\"expression\":\"'first'\",\"returnByValue\":true}"),
                execute("Runtime.evaluate", "{\"expression\":\"'second'\",\"returnByValue\":true}"),
                executeOther("Runtime.evaluate", "{\"expression\":\"console.log('fixture-other-devtools'); 'other'\",\"returnByValue\":true}")),
                "concurrent DevTools methods");
            Require(values[0].Contains("\"first\"") && values[1].Contains("\"second\"") && values[2].Contains("\"other\"") && events == 0,
                "DevTools message IDs and browser isolation");
            await navigate();
            Require(await Wait(loaded.Task, "Page.loadEventFired"), "load event timestamp");
        }
        finally { unsubscribe(OnEvent); }

        int count = events;
        await navigate();
        await Wait(execute("Runtime.evaluate", "{\"expression\":\"42\"}"), "observer removal barrier");
        Require(events == count, "removed DevTools event listener");
        bool unknown = false;
        try { await Wait(execute("Fixture.unknown", null), "unknown DevTools method"); }
        catch (DevToolsClientException error) { unknown = error.Response?.Code == -32601; }
        catch (InvalidOperationException error) { unknown = error.Message.Contains("-32601"); }
        Require(unknown, "DevTools unknown method error");
        return new { concurrent = true, isolated = true, loadEvent = true, unsubscribed = true, unknownCode = -32601 };
    }

    internal static async Task<T> Wait<T>(Task<T> task, string description)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(8))) != task) { throw new TimeoutException(description); }
        return await task;
    }

    internal static void Require(bool condition, string description)
    {
        if (!condition) { throw new InvalidOperationException(description); }
    }
}
