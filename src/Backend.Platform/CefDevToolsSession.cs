using Backend.Cef;
using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed class CefDevToolsSession(Action<string, string> @event)
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> pending = new();
        private CefReference? registration;
        private CefBrowser? browser;

        internal async Task<string> ExecuteAsync(Func<Action, Task> post, Func<CefBrowser> target, string method, string? parameters,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            int id = 0;
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await post(() =>
                {
                    if (deadline.IsCancellationRequested) { return; }
                    var native = target();
                    if (native.IsClosing) { completion.TrySetCanceled(); return; }
                    native.UseHost(host =>
                    {
                        if (registration == null)
                        {
                            registration = CefDevTools.Register(host, OnResult, OnDetached, OnEvent);
                            browser = native;
                            native.Closed += Close;
                        }
                        using var arguments = CefDevTools.ParseArguments(parameters);
                        id = native.NextDevToolsMessageId();
                        if (!pending.TryAdd(id, completion)) { throw new InvalidOperationException($"DevTools request {id} is already pending."); }
                        if (CefDevTools.Execute(host, id, method, arguments) != id)
                        {
                            throw new InvalidOperationException($"CEF did not submit DevTools method '{method}'.");
                        }
                        return 0;
                    });
                }).ConfigureAwait(false);
                return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            finally { pending.TryRemove(id, out _); }
        }

        private unsafe void OnResult(int id, bool success, nint payload, int length)
        {
            if (pending.TryRemove(id, out var result))
            {
                string json = Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)payload, length));
                if (success) { result.TrySetResult(json); }
                else { result.TrySetException(new InvalidOperationException(json)); }
            }
        }

        private unsafe void OnEvent(string name, nint payload, int length) =>
            @event(name, Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)payload, length)));

        private void OnDetached() => FinishPending(browser?.IsClosing == true);

        private void Close()
        {
            if (browser != null) { browser.Closed -= Close; }
            browser = null;
            var observer = registration;
            registration = null;
            observer?.Dispose();
            FinishPending(true);
        }

        private void FinishPending(bool closing)
        {
            foreach (var id in pending.Keys)
            {
                if (!pending.TryRemove(id, out var result)) { continue; }
                if (closing) { result.TrySetCanceled(); }
                else { result.TrySetException(new InvalidOperationException("The DevTools agent detached before the command returned.")); }
            }
        }
    }
}
