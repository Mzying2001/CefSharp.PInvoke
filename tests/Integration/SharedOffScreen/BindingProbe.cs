using CefSharp;
using CefSharp.Event;
using CefSharp.Internals;
using CefSharp.JavascriptBinding;
using CefSharp.ModelBinding;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class BindingProbe : IAsyncMethodInterceptor, IBinder, IJavascriptNameConverter
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);
        private sealed class Service
        {
            public int Read(int value) => value + 1;
            public int Read(int first, int second) => first + second;
            public Task<int> Fetch(int value) => Task.FromResult(value * 2);
        }

        public string ConvertToJavascript(MemberInfo member) => "js" + member.Name;
        public string ConvertReturnedObjectPropertyAndFieldToNameJavascript(MemberInfo member) => "out" + member.Name;
        public object Bind(object source, Type target) => target == typeof(int) ? Convert.ToInt32(source) : source;
        public object Intercept(Func<object[], object> run, object[] args, string name) => (int)run(args) + 10;
        public async Task<object> InterceptAsync(Func<object[], object> run, object[] args, string name) =>
            await (Task<int>)run(args) + 20;

        private static async Task VerifyMessageAsync(IWebBrowser control, IBrowser browser, List<string> results)
        {
            var delivered = new TaskCompletionSource<JavascriptMessageReceivedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            int count = 0;
            void Message(object sender, JavascriptMessageReceivedEventArgs args)
            {
                Interlocked.Increment(ref count);
                if (Thread.CurrentThread.IsThreadPoolThread && ReferenceEquals(sender, control)) delivered.TrySetResult(args);
                else delivered.TrySetException(new InvalidOperationException("Unexpected message sender or thread"));
            }
            control.JavascriptMessageReceived += Message;
            const string script = """
                (() => {
                    const api = globalThis.CefSharp ?? globalThis.cefSharp;
                    const value = 'fixture-消息';
                    return Object.prototype.toString.call(api.PostMessage ? api.PostMessage(value) : api.postMessage(value));
                })()
                """;
            try
            {
                var reply = await control.EvaluateScriptAsync(script).WaitAsync(Timeout);
                if (!reply.Success) throw new InvalidOperationException("PostMessage: " + reply.Message);
                var message = await delivered.Task.WaitAsync(Timeout);
                bool released = await Cef.UIThreadTaskFactory.StartNew(() => message.Frame.IsDisposed);
                if ((object)message.Message is not "fixture-消息" || message.Browser.Identifier != browser.Identifier ||
                    !released || reply.Result is not "[object Null]")
                    throw new InvalidOperationException($"PostMessage: {(object)message.Message}, released {released}, return {reply.Result}");
            }
            finally { control.JavascriptMessageReceived -= Message; }
            var received = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Next(object sender, JavascriptMessageReceivedEventArgs args) => received.TrySetResult((object)args.Message);
            control.JavascriptMessageReceived += Next;
            try
            {
                var second = await control.EvaluateScriptAsync(script.Replace("'fixture-消息'", "{id: 7, text: '你好'}")).WaitAsync(Timeout);
                if (!second.Success || await received.Task.WaitAsync(Timeout) is not IDictionary<string, object> payload ||
                    !Equals(payload["id"], 7) || !Equals(payload["text"], "你好") || count != 1)
                    throw new InvalidOperationException("PostMessage structured payload or event removal");
            }
            finally { control.JavascriptMessageReceived -= Next; }
            results.Add("binding.message");
        }

        public static async Task VerifyAsync(IWebBrowser control, IBrowser browser, List<string> results)
        {
            await VerifyMessageAsync(control, browser, results);
            const string url = "https://fixture.invalid/";
            using IJavascriptObjectRepositoryInternal repository = new JavascriptObjectRepository();
            var probe = new BindingProbe();
            repository.NameConverter = probe;
            repository.IsBrowserInitialized = true;
            if (repository.NameConverter != probe || !repository.IsBrowserInitialized || repository.Settings == null ||
                repository.HasBoundObjects) { throw new InvalidOperationException("Initial binding state"); }
            var options = new BindingOptions { MethodInterceptor = probe, Binder = probe };
            int resolved = 0;
            void Resolve(object sender, JavascriptBindingEventArgs e)
            {
                resolved++;
                if (e.ObjectName == "service") { repository.Register("service", new Service(), options); }
            }
            repository.ResolveObject += Resolve;
            var service = repository.GetObjects(url, new List<string> { "service" }).Single();
            repository.ResolveObject -= Resolve;
            if (!repository.HasBoundObjects || !repository.IsBound("service") ||
                repository.GetLegacyBoundObjects(url).Single().Id != service.Id || resolved != 1 ||
                service.Methods.Count(m => m.JavascriptName == "jsRead") != 2)
                throw new InvalidOperationException("Resolution, overloads or name conversion");

            var single = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var batch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Bound(object sender, JavascriptBindingCompleteEventArgs e) =>
                single.TrySetResult(e.ObjectName == "service" && Thread.CurrentThread.IsThreadPoolThread);
            void Multiple(object sender, JavascriptBindingMultipleCompleteEventArgs e) =>
                batch.TrySetResult(e.ObjectNames.Single() == "service" && Thread.CurrentThread.IsThreadPoolThread);
            repository.ObjectBoundInJavascript += Bound;
            repository.ObjectsBoundInJavascript += Multiple;
            repository.ObjectsBound(new() { Tuple.Create("service", false, false) });
            if (!await single.Task.WaitAsync(Timeout) || !await batch.Task.WaitAsync(Timeout))
                throw new InvalidOperationException("Binding notifications");
            repository.ObjectBoundInJavascript -= Bound;
            repository.ObjectsBoundInJavascript -= Multiple;

            var sync = repository.TryCallMethod(service.Id, "jsRead", new object[] { "4" });
            var asyncCall = await repository.TryCallMethodAsync(service.Id, "jsFetch", new object[] { "4" }).WaitAsync(Timeout);
            if (!sync.Success || sync.ReturnValue is not 15 || !asyncCall.Success || asyncCall.ReturnValue is not 28)
                throw new InvalidOperationException($"Interception {sync.Exception} {sync.ReturnValue} {asyncCall.Exception} {asyncCall.ReturnValue}");
            using IMethodRunnerQueue runner = new MethodRunnerQueue(repository);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Complete(object sender, MethodInvocationCompleteArgs e) =>
                done.TrySetResult(e.Result.Success && e.Result.CallbackId == 19 && e.Result.Result is 16);
            runner.MethodInvocationComplete += Complete;
            runner.Enqueue(new MethodInvocation(1, "frame", service.Id, "jsRead", 19) { Parameters = { "5" } });
            if (!await done.Task.WaitAsync(Timeout)) { throw new InvalidOperationException("Method queue result"); }
            runner.MethodInvocationComplete -= Complete;
            if (!repository.UnRegister("service") || repository.UnRegister("service") ||
                repository.TryCallMethod(service.Id, "jsRead", new object[] { 1 }).Success)
                throw new InvalidOperationException("Stale service");
            repository.Register("again", new Service(), options);
            repository.UnRegisterAll();
            if (repository.HasBoundObjects || repository.IsBound("again")) { throw new InvalidOperationException("Unregister all"); }
            results.Add("binding.repository");

            var function = await control.EvaluateScriptAsync("value => typeof value === 'object' ? value.Child.Count : value + 1", Timeout);
            using var callback = (IJavascriptCallback)function.Result;
            long identity = callback.Id;
            if (callback.IsDisposed || !callback.CanExecute || callback.Id != identity ||
                (await callback.ExecuteAsync(40).WaitAsync(Timeout)).Result is not 41 ||
                (await callback.ExecuteWithTimeoutAsync(Timeout, 41).WaitAsync(Timeout)).Result is not 42)
                throw new InvalidOperationException("Callback identity or return value");
            using var main = browser.MainFrame;
            var factory = ((IWebBrowserInternal)control).BrowserAdapter.JavascriptCallbackFactory;
            using var proxy = factory.Create(new JavascriptCallback
            {
                BrowserId = browser.Identifier, FrameId = main.Identifier, Id = identity
            });
            var nested = await proxy.ExecuteAsync(new { Child = new { Count = 43 } }).WaitAsync(Timeout);
            if (proxy.Id != identity || !nested.Success || nested.Result is not 43)
                throw new InvalidOperationException("Callback factory or nested property conversion " + nested.Message);
            callback.Dispose();
            if (!callback.IsDisposed || callback.CanExecute) { throw new InvalidOperationException("Disposed callback"); }
            results.Add("binding.callback");
        }
    }
}
