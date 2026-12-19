using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Cef
{
    internal sealed class CefShutdown
    {
        private readonly object gate = new object();
        private readonly Dictionary<int, BrowserState> browsers = new Dictionary<int, BrowserState>();
        private readonly Dictionary<long, Task> requests = new Dictionary<long, Task>();
        private readonly CancellationTokenSource stopping = new CancellationTokenSource();
        private readonly TaskCompletionSource<bool> lastClose = Completion();
        private readonly Func<Action, Task> postToCefUi;
        private readonly Action<Action> dispatchToOwner;
        private readonly Action releaseRoots;
        private readonly Action shutdownNative;
        private readonly Func<IEnumerable<int>> helperPids;
        private readonly ulong ownerThread;
        private Task? shutdown;
        private bool closingBrowsers;

        private sealed class BrowserState
        {
            internal BrowserState(CefBrowser browser) => Browser = browser;
            internal CefBrowser Browser { get; }
            internal TaskCompletionSource<bool> Closed { get; } = Completion();
            internal Task? CloseRequest { get; set; }
        }

        internal CefShutdown(Action<Action> dispatchToOwner, Action releaseRoots, Func<IEnumerable<int>> helperPids, Action? afterShutdown)
            : this(action => CefThreads.Post(cef_thread_id_t.TID_UI, action), dispatchToOwner,
                releaseRoots, () =>
                {
                    System.Diagnostics.Trace.TraceInformation("Entering cef_shutdown on thread {0}.", CefThreads.ThreadId);
                    NativeMethods.cef_shutdown();
                    System.Diagnostics.Trace.TraceInformation("Returned from cef_shutdown on thread {0}.", CefThreads.ThreadId);
                    afterShutdown?.Invoke();
                }, helperPids)
        {
        }

        internal CefShutdown(Func<Action, Task> postToCefUi, Action<Action> dispatchToOwner,
            Action releaseRoots, Action shutdownNative, Func<IEnumerable<int>> helperPids)
        {
            this.postToCefUi = postToCefUi;
            this.dispatchToOwner = dispatchToOwner;
            this.releaseRoots = releaseRoots;
            this.shutdownNative = shutdownNative;
            this.helperPids = helperPids;
            ownerThread = CefThreads.ThreadId;
        }

        internal void BrowserOpened(nint browser)
        {
            int id = CefBrowser.Identifier(browser);
            lock (gate)
            {
                if (closingBrowsers)
                {
                    throw new InvalidOperationException("Browser creation must finish on the CEF UI thread before closing begins.");
                }
                if (!browsers.ContainsKey(id))
                {
                    browsers.Add(id, new BrowserState(CefBrowser.Retain(browser)));
                }
            }
        }

        internal void RequireOpen()
        {
            lock (gate)
            {
                if (shutdown != null)
                {
                    throw new InvalidOperationException("CEF is shutting down.");
                }
            }
        }

        internal void BrowserClosed(nint browser)
        {
            int id = CefBrowser.Identifier(browser);
            lock (gate)
            {
                if (browsers.TryGetValue(id, out var closed))
                {
                    browsers.Remove(id);
                    closed.Browser.Dispose();
                    closed.Closed.TrySetResult(true);
                }
                SignalLastClose();
            }
        }

        internal CefBrowser GetBrowser(int id)
        {
            lock (gate)
            {
                return browsers.TryGetValue(id, out var state) ? state.Browser :
                    throw new InvalidOperationException($"CEF browser {id} is closed.");
            }
        }

        internal Task CloseBrowserAsync(int id)
        {
            lock (gate)
            {
                if (!browsers.TryGetValue(id, out var state))
                {
                    return Task.CompletedTask;
                }
                return shutdown != null ? state.Closed.Task : state.CloseRequest ??= RequestCloseAsync(state);
            }
        }

        private async Task RequestCloseAsync(BrowserState state)
        {
            await postToCefUi(state.Browser.Close).ConfigureAwait(false);
            await state.Closed.Task.ConfigureAwait(false);
        }

        internal Task Submit(long id, cef_thread_id_t thread, Action action)
        {
            lock (gate)
            {
                if (shutdown != null)
                {
                    throw new InvalidOperationException("CEF is shutting down.");
                }
                if (requests.ContainsKey(id))
                {
                    throw new ArgumentException($"CEF request {id} is already pending.", nameof(id));
                }
                Task task = CefThreads.Post(thread, action, stopping.Token);
                requests.Add(id, task);
                task.ContinueWith(_ =>
                {
                    lock (gate)
                    {
                        requests.Remove(id);
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                return task;
            }
        }

        // Once cef_run_message_loop returns, Chromium cannot be pumped again.
        internal void StopAfterLoop()
        {
            if (CefThreads.ThreadId != ownerThread) { throw new InvalidOperationException("Wrong CEF shutdown thread."); }
            lock (gate)
            {
                if (browsers.Count != 0 || requests.Values.Any(task => !task.IsCompleted))
                {
                    throw new InvalidOperationException("Close browsers and finish pending work before quitting the CEF loop.");
                }
                shutdown = Task.CompletedTask;
            }
            stopping.Cancel();
            releaseRoots();
            shutdownNative();
            stopping.Dispose();
        }

        internal async Task StopAsync(TimeSpan timeout)
        {
            Task completion;
            lock (gate)
            {
                completion = shutdown ??= Task.Run(FinishAsync);
            }
            using var timer = new CancellationTokenSource();
            if (await Task.WhenAny(completion, Task.Delay(timeout, timer.Token)).ConfigureAwait(false) != completion)
            {
                string pending;
                int browserCount;
                lock (gate)
                {
                    pending = string.Join(",", requests.Keys);
                    browserCount = browsers.Count;
                }
                throw new TimeoutException($"CEF shutdown timed out. PID {CefThreads.ProcessId}, TID {CefThreads.ThreadId}, " +
                    $"owner TID {ownerThread}, browsers {browserCount}, pending requests [{pending}], " +
                    $"helper PIDs [{string.Join(",", helperPids())}].");
            }
            timer.Cancel();
            await completion.ConfigureAwait(false);
        }

        private async Task FinishAsync()
        {
            stopping.Cancel();
            await postToCefUi(() =>
            {
                CefBrowser[] snapshot;
                lock (gate)
                {
                    closingBrowsers = true;
                    snapshot = browsers.Values.Select(state => state.Browser).ToArray();
                    SignalLastClose();
                }
                foreach (CefBrowser browser in snapshot)
                {
                    browser.Close();
                }
            }).ConfigureAwait(false);
            await lastClose.Task.ConfigureAwait(false);
            // Drain the UI queue past the last native OnBeforeClose before releasing roots.
            await postToCefUi(() => { }).ConfigureAwait(false);

            Task[] pending;
            lock (gate)
            {
                pending = requests.Values.ToArray();
            }
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                CefCallbackObject.Report("shutdown_drain", 0, error);
            }

            var dispatched = Completion();
            dispatchToOwner(() =>
            {
                try
                {
                    if (CefThreads.ThreadId != ownerThread)
                    {
                        throw new InvalidOperationException($"CEF Shutdown requires initialization TID {ownerThread}.");
                    }
                    releaseRoots();
                    shutdownNative();
                    stopping.Dispose();
                    dispatched.TrySetResult(true);
                }
                catch (Exception error)
                {
                    dispatched.TrySetException(error);
                }
            });
            await dispatched.Task.ConfigureAwait(false);
        }

        private void SignalLastClose()
        {
            if (closingBrowsers && browsers.Count == 0)
            {
                lastClose.TrySetResult(true);
            }
        }

        private static TaskCompletionSource<bool> Completion() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
