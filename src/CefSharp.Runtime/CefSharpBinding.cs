using Backend.Ipc;
using Backend.Platform;
using CefSharp.Internals;
using CefSharp.JavascriptBinding;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace CefSharp.PInvoke
{
    internal sealed class CefSharpBinding : ScriptBinding, IJavascriptCallbackFactory, IDisposable
    {
        private sealed class AsyncRepository : JavascriptObjectRepository, IJavascriptObjectRepository
        {
            void IJavascriptObjectRepository.Register(string name, object value, bool isAsync, BindingOptions? options)
            {
                if (!isAsync) { throw new NotSupportedException("Synchronous WCF JavaScript binding is not supported."); }
                Register(name, value, true, options);
            }
        }

        private sealed class Invocation(int browserId, string frame)
        {
            internal int BrowserId { get; } = browserId;
            internal string Frame { get; } = frame;
            internal TaskCompletionSource<object?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly ConcurrentDictionary<long, Invocation> pending = new();
        private readonly ConcurrentDictionary<Tuple<int, string, long>, WeakReference<Callback>> callbacks = new();
        private BindingSettings? settings;
        private long nextId;
        private long nextCallbackId;
        private int disposed;
        internal IJavascriptObjectRepositoryInternal Repository { get; } = new AsyncRepository();
        internal IMethodRunnerQueue MethodRunner { get; }

        internal CefSharpBinding()
        {
            MethodRunner = CefSharpSettings.ConcurrentTaskExecution ? new ConcurrentMethodRunnerQueue(Repository) : new MethodRunnerQueue(Repository);
            MethodRunner.MethodInvocationComplete += OnMethodComplete;
        }

        internal override BindingSettings Settings => settings ?? throw new InvalidOperationException("JavaScript binding settings are not initialized.");

        internal void Initialize(string url)
        {
            var source = Repository.Settings;
            source.Freeze();
            var legacy = source.LegacyBindingEnabled ? Describe(Repository.GetLegacyBoundObjects(url)) : Array.Empty<object?>();
            settings = new BindingSettings(source.JavascriptBindingApiEnabled, source.JavascriptBindingApiGlobalObjectName ?? string.Empty,
                source.JavascriptBindingApiAllowOrigins?.ToArray() ?? Array.Empty<string>(), legacy);
        }

        internal override object?[] Resolve(string url, List<string> names) => Describe(Repository.GetObjects(url, names));

        private static object?[] Describe(List<JavascriptObject> objects) => objects
            .Where(item => item.IsAsync)
            .Select(item => (object?)new object?[]
            {
                item.JavascriptName, item.Id.ToString(CultureInfo.InvariantCulture),
                item.Methods.Select(method => method.JavascriptName).Distinct(StringComparer.Ordinal).ToArray()
            }).ToArray();

        internal override void NotifyBound(List<Tuple<string, bool, bool>> objects) => Repository.ObjectsBound(objects);

        internal override Task<object?> InvokeAsync(int browser, string frame, long target, string method, object?[] arguments)
        {
            long id = Interlocked.Increment(ref nextId);
            var pendingCall = new Invocation(browser, frame);
            pending.TryAdd(id, pendingCall);
            try
            {
                if (Volatile.Read(ref disposed) != 0) { throw new ObjectDisposedException(nameof(CefSharpBinding)); }
                var invocation = new MethodInvocation(browser, frame, target, method, id);
                invocation.Parameters.AddRange(arguments!);
                MethodRunner.Enqueue(invocation);
            }
            catch
            {
                pending.TryRemove(id, out _);
                throw;
            }
            return pendingCall.Completion.Task;
        }

        private void OnMethodComplete(object? sender, MethodInvocationCompleteArgs args)
        {
            var result = args.Result;
            if (!result.CallbackId.HasValue || !pending.TryRemove(result.CallbackId.Value, out var call)) { return; }
            try
            {
                if (!result.Success) { throw new InvalidOperationException(result.Message); }
                call.Completion.TrySetResult(Serialize(result.Result, result.NameConverter, new List<object>()));
            }
            catch (Exception error) { call.Completion.TrySetException(error); }
        }

        internal override object CreateCallback(ScriptContext context, ScriptCallback callback)
        {
            long callbackId = Interlocked.Increment(ref nextCallbackId);
            var key = Tuple.Create(context.BrowserId, context.FrameId, callbackId);
            var registry = callbacks;
            var adapter = new Callback(callbackId, callback, new WeakReference<IJavascriptObjectRepositoryInternal>(Repository),
                () => registry.TryRemove(key, out _));
            callbacks[key] = new WeakReference<Callback>(adapter);
            return adapter;
        }

        public IJavascriptCallback Create(JavascriptCallback callback)
        {
            if (callbacks.TryGetValue(Tuple.Create(callback.BrowserId, callback.FrameId, callback.Id), out var reference) &&
                reference.TryGetTarget(out var target) && target.CanExecute)
            {
                return target;
            }
            throw new InvalidOperationException("The JavaScript callback is no longer available.");
        }

        internal override void Retire(int browserId, string? frame) => RetireInvocations(browserId, frame);

        private void RetireInvocations(int? browserId, string? frame)
        {
            foreach (var call in pending)
            {
                if ((browserId == null || call.Value.BrowserId == browserId) &&
                    (frame == null || call.Value.Frame == frame) && pending.TryRemove(call.Key, out var removed))
                {
                    removed.Completion.TrySetCanceled();
                }
            }
            foreach (var callback in callbacks)
            {
                if ((browserId == null || callback.Key.Item1 == browserId) &&
                    (frame == null || callback.Key.Item2 == frame) && callbacks.TryRemove(callback.Key, out var reference) &&
                    reference.TryGetTarget(out var target))
                {
                    target.Invalidate();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
            MethodRunner.MethodInvocationComplete -= OnMethodComplete;
            MethodRunner.Dispose();
            RetireInvocations(null, null);
            Repository.Dispose();
        }

        private sealed class Callback(long id, ScriptCallback callback, WeakReference<IJavascriptObjectRepositoryInternal> repository,
            Action remove) : IJavascriptCallback
        {
            public long Id => !IsDisposed ? id : throw new ObjectDisposedException("JavascriptCallbackProxy");
            public bool IsDisposed => callback.IsDisposed;
            public bool CanExecute => callback.CanExecute;
            public Task<JavascriptResponse> ExecuteAsync(params object[] parms) => ExecuteWithTimeoutAsync(null, parms);

            public Task<JavascriptResponse> ExecuteWithTimeoutAsync(TimeSpan? timeout, params object[] parms)
            {
                if (IsDisposed) { throw new ObjectDisposedException("JavascriptCallbackProxy"); }
                var converter = repository.TryGetTarget(out var target) ? target.NameConverter : null;
                var arguments = (object?[])Serialize(parms ?? Array.Empty<object>(), converter, new List<object>())!;
                return MapAsync(callback.ExecuteAsync(timeout, arguments));
            }

            private static async Task<JavascriptResponse> MapAsync(Task<ScriptEvaluation> task)
            {
                var response = await task.ConfigureAwait(false);
                return new JavascriptResponse { Success = response.Success, Message = response.Message, Result = response.Result };
            }

            public void Dispose()
            {
                GC.SuppressFinalize(this);
                Release();
            }

            internal void Invalidate() => callback.Invalidate();
            ~Callback() => Release();

            private void Release()
            {
                callback.Dispose();
                remove();
            }
        }

        private static object? Serialize(object? value, IJavascriptNameConverter? converter, List<object> path)
        {
            if (value is null or bool or int or double or string or DateTime) { return value; }
            if (value is char character) { return (int)character; }
            if (value is Enum)
            {
                var underlying = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture);
                return Serialize(underlying, converter, path);
            }
            if (value is sbyte or byte or short or ushort) { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
            if (value is uint or long or ulong or float or decimal) { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
            if (path.Any(item => ReferenceEquals(item, value))) { return null; }
            if (path.Count >= ScriptValue.MaxDepth) { throw new InvalidOperationException("CEF script value exceeds the nesting limit."); }
            path.Add(value);
            try
            {
                if (value is IDictionary<string, object?> entries)
                {
                    return entries.ToDictionary(entry => entry.Key, entry => Serialize(entry.Value, converter, path), StringComparer.Ordinal);
                }
                if (value is IDictionary dictionary)
                {
                    var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                        properties[key] = Serialize(entry.Value, converter, path);
                    }
                    return properties;
                }
                if (value is IEnumerable sequence)
                {
                    return sequence.Cast<object?>().Select(item => Serialize(item, converter, path)).ToArray();
                }
                var result = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (property.GetGetMethod() != null && property.GetIndexParameters().Length == 0)
                    {
                        result[GetName(property, converter)] = Serialize(property.GetValue(value), converter, path);
                    }
                }
                foreach (var field in value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
                {
                    result[GetName(field, converter)] = Serialize(field.GetValue(value), converter, path);
                }
                return result;
            }
            finally { path.RemoveAt(path.Count - 1); }
        }

        private static string GetName(MemberInfo member, IJavascriptNameConverter? converter) =>
            converter?.ConvertReturnedObjectPropertyAndFieldToNameJavascript(member) ?? member.Name;
    }
}
