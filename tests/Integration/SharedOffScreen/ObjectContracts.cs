using CefSharp;
using CefSharp.Callback;
using CefSharp.Internals;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kind = CefSharp.Enums.ValueType;

namespace SharedOffScreen
{
    public static class ObjectContracts
    {
        private static void Check(bool valid, string name)
        {
            if (!valid) { throw new InvalidOperationException(name); }
        }

        public static List<string> Managed()
        {
            var results = new List<string>();
            VerifySettings(results);
            IBaseTimeConverter time = new BaseTimeConverter();
            var epoch = DateTime.FromFileTimeUtc(0);
            foreach (long micros in new long[] { -1000001, -1, 0, 1, 12345678901234567 })
            {
                var date = epoch.AddTicks(micros * 10);
                Check(time.FromBaseTimeToDateTime(micros).ToUniversalTime() == date, "base time");
                Check(time.FromDateTimeToBaseTime(date.AddTicks(Math.Sign(micros) * 9)) == micros, "microsecond precision");
            }
            Check(time.FromBaseTimeToDateTime(265046774400000000) == DateTime.MaxValue, "upper limit");
            results.Add("time.roundtrip");
            using IBrowserRefCounter counter = new BrowserRefCounter();
            counter.EnableLogging();
            counter.Increment(typeof(IWebBrowser));
            counter.Increment(typeof(IBrowser));
            Check(counter.Count == 2 && !counter.Decrement(typeof(IBrowser)), "two browsers");
            counter.WaitForBrowsersToClose(1);
            Check(counter.Count == 1, "timeout");
            try
            {
                counter.WaitForBrowsersToClose(100, new CancellationToken(true));
                throw new InvalidOperationException("Cancellation ignored");
            }
            catch (OperationCanceledException) { results.Add("counter.cancel"); }
            Check(counter.Decrement(typeof(IWebBrowser)) && counter.Count == 0, "last browser");
            counter.WaitForBrowsersToClose(100, CancellationToken.None);
            Check(counter.GetLog().Contains("Incremented") && counter.GetLog().Contains("Decremented"), "log");
            results.Add("counter.lifecycle");
            return results;
        }

        private static void VerifySettings(List<string> results)
        {
            using IBrowserSettings settings = new BrowserSettings();
            using IBrowserSettings copy = new BrowserSettings(autoDispose: true);
            Check(!settings.AutoDispose && copy.AutoDispose && !settings.IsDisposed, "settings lifetime");
            var native = settings.UnWrap();
            foreach (var property in typeof(IBrowserSettings).GetProperties())
            {
                if (!property.CanWrite) { continue; }
                var type = property.PropertyType;
                object initial = type == typeof(string) ? string.Empty : Activator.CreateInstance(type);
                Check(Equals(initial, property.GetValue(settings)), property.Name + " default");
                object value = type == typeof(string) ? "Fixture 测试" :
                    type == typeof(uint) ? 0xff123456u : type == typeof(int) ? 19 : CefState.Disabled;
                property.SetValue(settings, value);
                Check(Equals(property.GetValue(native), value), property.Name + " write");
                property.SetValue(copy, property.GetValue(settings));
                property.SetValue(settings, initial);
                Check(Equals(property.GetValue(copy), value) && Equals(property.GetValue(settings), initial),
                    property.Name + " independent copy");
            }
            settings.Dispose();
            Check(settings.IsDisposed && !copy.IsDisposed, "independent settings disposal");
            results.Add("settings.lifetime");
            results.Add("settings.roundtrip");
        }

        public static async Task FramesAsync(IBrowser browser, List<string> results)
        {
            var timeout = TimeSpan.FromSeconds(5);
            using var main = browser.MainFrame;
            using var child = browser.GetFrameByName("script-frame");
            using var parent = child?.Parent;
            using var found = browser.GetFrameByIdentifier(child?.Identifier ?? string.Empty);
            var frames = browser.GetAllFrames();
            try
            {
                var ids = browser.GetFrameIdentifiers();
                Check(browser.IsValid && !browser.IsDisposed && browser.Identifier > 0 && !browser.IsPopup &&
                    browser.HasDocument && browser.GetHost() != null && browser.IsSame(main.Browser), "browser state");
                Check(main.IsMain && main.IsValid && main.Url.StartsWith("http://") && child != null &&
                    !child.IsMain && child.Name == "script-frame" && child.IsValid && !child.IsDisposed &&
                    parent?.Identifier == main.Identifier && found?.Identifier == child.Identifier, "frame identity");
                Check(ids.Count == browser.GetFrameCount() && ids.Count >= 2 && ids.Distinct().Count() == ids.Count &&
                    ids.OrderBy(id => id).SequenceEqual(frames.Select(frame => frame.Identifier).OrderBy(id => id)) &&
                    browser.GetFrameNames().Contains(child.Name), "frame enumeration");
                results.Add("browser.state");
                results.Add("frame.identity");
                results.Add("frame.enumeration");
                var source = new TaskStringVisitor();
                var text = new TaskStringVisitor();
                child.GetSource(source);
                child.GetText(text);
                var html = await source.Task.WaitAsync(timeout);
                Check(html.Contains("window.scope") && html == await child.GetSourceAsync().WaitAsync(timeout) &&
                    await text.Task.WaitAsync(timeout) == await child.GetTextAsync().WaitAsync(timeout), "frame content");
                results.Add("frame.content");
                using var request = child.CreateRequest(true);
                using var empty = child.CreateRequest(false);
                Check(request.PostData != null && empty.PostData == null, "frame request initialization");
                results.Add("frame.request");
                child.ExecuteJavaScriptAsync("window.frameProbe = window.scope + '-probe'", "https://fixture.invalid/frame.js", 1);
                var script = await child.EvaluateScriptAsync("window.frameProbe").WaitAsync(timeout);
                Check(script.Success && script.Result is "child-probe", "frame script target");
                results.Add("frame.script");
                found.Dispose();
                Check(found.IsDisposed && child.IsValid, "independent frame ownership");
                results.Add("frame.disposal");
            }
            finally
            {
                foreach (var frame in frames) { frame.Dispose(); }
            }
        }

        private sealed class Observer : IDevToolsMessageObserver
        {
            internal IRegistration Registration;
            internal int Id;
            internal int Calls;
            internal readonly TaskCompletionSource<bool> Received = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void OnDevToolsMethodResult(IBrowser browser, int messageId, bool success, Stream result)
            {
                Interlocked.Increment(ref Calls);
                if (messageId != Id) { return; }
                Registration.Dispose();
                Received.TrySetResult(success && Cef.CurrentlyOnThread(CefThreadIds.TID_UI));
            }

            public bool OnDevToolsMessage(IBrowser browser, Stream message) => false;
            public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters) { }
            public void OnDevToolsAgentAttached(IBrowser browser) { }
            public void OnDevToolsAgentDetached(IBrowser browser) { }
            public void Dispose() { }
        }

        public static async Task RegistrationAsync(IBrowserHost host, List<string> results)
        {
            using var observer = new Observer();
            async Task Execute(Observer target)
            {
                await Cef.UIThreadTaskFactory.StartNew(() =>
                {
                    target.Registration = host.AddDevToolsMessageObserver(target);
                    target.Id = host.GetNextDevToolsMessageId();
                    Check(host.ExecuteDevToolsMethod(target.Id, "Runtime.evaluate", "{\"expression\":\"1+1\"}") == target.Id,
                        "DevTools submission");
                });
                Check(await target.Received.Task.WaitAsync(TimeSpan.FromSeconds(5)), "method callback");
                target.Registration.Dispose();
            }
            await Execute(observer);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var fence = new Observer();
            await Execute(fence);
            Check(observer.Calls == 1 && fence.Calls == 1, "registration after disposal");
            results.Add("registration.unregister");
        }

        public sealed class Values : IAccessibilityHandler
        {
            private readonly TaskCompletionSource<IValue> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void OnAccessibilityLocationChange(IValue value) => value.Dispose();
            public void OnAccessibilityTreeChange(IValue value)
            {
                if (!received.TrySetResult(value)) { value.Dispose(); }
            }

            public async Task VerifyAsync(IBrowserHost host, List<string> results)
            {
                host.SetAccessibilityState(CefState.Enabled);
                using var root = await received.Task.WaitAsync(TimeSpan.FromSeconds(8));
                GC.Collect();
                GC.WaitForPendingFinalizers();
                var kinds = new HashSet<Kind>();
                Check(root.GetObject() is IDictionary<string, object>, "dictionary conversion");
                Visit(root, kinds);
                Check(kinds.Contains(Kind.Dictionary) && kinds.Contains(Kind.List), "nested accessibility values");
                foreach (var kind in kinds) { results.Add("value." + kind); }
                root.Dispose();
                try { _ = root.Type; }
                catch (ObjectDisposedException) { results.Add("value.disposed"); return; }
                throw new InvalidOperationException("Value survived disposal");
            }

            private static void Visit(IValue value, HashSet<Kind> kinds)
            {
                using (value)
                {
                    kinds.Add(value.Type);
                    switch (value.Type)
                    {
                        case Kind.Dictionary:
                            var map = value.GetDictionary();
                            if (map != null) { foreach (var child in map.Values) { Visit(child, kinds); } }
                            break;
                        case Kind.List:
                            foreach (var child in value.GetList()) { Visit(child, kinds); }
                            break;
                        case Kind.Bool: Check(Equals(value.GetObject(), value.GetBool()), "bool"); break;
                        case Kind.Double: Check(Equals(value.GetObject(), value.GetDouble()), "double"); break;
                        case Kind.Int:
                            Check(Equals(value.GetObject(), value.GetInt()) && value.GetDictionary() == null, "int and null dictionary");
                            break;
                        case Kind.String: Check(Equals(value.GetObject(), value.GetString()), "string"); break;
                        case Kind.Null: Check(value.GetObject() == null, "null"); break;
                    }
                }
            }
        }
    }
}
