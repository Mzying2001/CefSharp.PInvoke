using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal abstract class ScriptBinding
    {
        internal abstract BindingSettings Settings { get; }
        internal abstract object?[] Resolve(string url, List<string> names);
        internal abstract void NotifyBound(List<Tuple<string, bool, bool>> objects);
        internal abstract Task<object?> InvokeAsync(int browser, string frame, long target, string method, object?[] arguments);
        internal abstract object CreateCallback(ScriptContext context, ScriptCallback callback);
        internal abstract void Retire(int browserId, string? frame);
    }

    internal sealed class ScriptCallback(Func<bool> isCurrent, Func<TimeSpan?, object?[], Task<ScriptEvaluation>> execute, Action release) : IDisposable
    {
        private sealed class Connection(Func<bool> current, Func<TimeSpan?, object?[], Task<ScriptEvaluation>> invoke, Action release)
        {
            internal Func<bool> IsCurrent { get; } = current;
            internal Func<TimeSpan?, object?[], Task<ScriptEvaluation>> Invoke { get; } = invoke;
            internal Action Release { get; } = release;
        }

        private Connection? connection = new(isCurrent, execute, release);
        private int disposed;
        internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
        internal bool CanExecute => !IsDisposed && Volatile.Read(ref connection)?.IsCurrent() == true;

        internal Task<ScriptEvaluation> ExecuteAsync(TimeSpan? timeout, object?[] arguments)
        {
            var current = Volatile.Read(ref connection);
            return !IsDisposed && current?.IsCurrent() == true ? current.Invoke(timeout, arguments) :
                Task.FromResult(new ScriptEvaluation(false, "The JavaScript callback is no longer available.", null));
        }

        internal void Invalidate() => Interlocked.Exchange(ref connection, null);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
            var current = Interlocked.Exchange(ref connection, null);
            if (current?.IsCurrent() == true) { current.Release(); }
        }
    }
}
