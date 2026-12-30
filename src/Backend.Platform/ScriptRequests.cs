using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed class ScriptEvaluation(bool success, string? message, object? result)
    {
        internal bool Success { get; } = success;
        internal string? Message { get; } = message;
        internal object? Result { get; } = result;
    }

    internal sealed partial class ScriptRequests
    {
        private sealed class Pending(ScriptContext context)
        {
            internal ScriptContext Context { get; } = context;

            // Retain the frame used for dispatch so a later timeout or cancellation can notify the renderer.
            internal CefReference? SentFrame { get; set; }
            internal readonly TaskCompletionSource<ScriptEvaluation> Completion =
                new TaskCompletionSource<ScriptEvaluation>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class BrowserContexts
        {
            internal readonly Dictionary<string, Guid> Frames = new Dictionary<string, Guid>(StringComparer.Ordinal);
            internal string? MainFrame;
            internal InvalidOperationException? ProtocolError;
            internal TaskCompletionSource<ScriptContext>? MainContextReady;
            internal BindingConnection? Binding;
        }

        private readonly object gate = new object();
        private readonly Dictionary<long, Pending> pending = new Dictionary<long, Pending>();
        private readonly Dictionary<int, BrowserContexts> browsers = new Dictionary<int, BrowserContexts>();
        private long nextId;

        internal int PendingCount
        {
            get { lock (gate) { return pending.Count; } }
        }

        internal void OpenBrowser(int browserId)
        {
            lock (gate)
            {
                browsers.Add(browserId, new BrowserContexts());
            }
        }

        internal void RejectRenderer(int browserId, InvalidOperationException failure)
        {
            lock (gate)
            {
                if (!browsers.TryGetValue(browserId, out var browser)) { return; }
                browser.ProtocolError = failure;
                browser.MainContextReady?.TrySetException(failure);
                CancelMatching(browserId, null, default);
            }
        }

        internal Task<ScriptEvaluation> EvaluateAsync(Func<Action, Task> post, int browserId,
            Func<CefFrame?>? getFrame, CefFrame? ownedFrame, string script, string scriptUrl, int startLine,
            TimeSpan? timeout, bool useIife, CancellationToken cancellationToken = default, ScriptContext? expected = null) =>
            SendAsync(post, browserId, getFrame, ownedFrame, expected, timeout, cancellationToken,
                ScriptMessageKind.Evaluate, 4, (list, id) =>
                {
                    string code = useIife ? "(function() { let cefSharpInternalCallbackId = " + id.ToString(CultureInfo.InvariantCulture) +
                        "; " + script + " })();" : script;
                    list.SetString(ScriptMessage.HeaderSize + 1, code);
                    list.SetString(ScriptMessage.HeaderSize + 2, scriptUrl);
                    list.SetInt(ScriptMessage.HeaderSize + 3, startLine);
                });

        internal Task<ScriptContext> WaitForMainContextAsync(int browserId)
        {
            lock (gate)
            {
                if (!browsers.TryGetValue(browserId, out var browser))
                {
                    throw new InvalidOperationException($"CEF browser {browserId} is unavailable.");
                }
                if (browser.ProtocolError != null) { throw browser.ProtocolError; }
                if (browser.MainFrame is string frameId && browser.Frames.TryGetValue(frameId, out Guid generation))
                {
                    return Task.FromResult(new ScriptContext(browserId, frameId, generation));
                }
                browser.MainContextReady ??= new TaskCompletionSource<ScriptContext>(TaskCreationOptions.RunContinuationsAsynchronously);
                return browser.MainContextReady.Task;
            }
        }

        private async Task<ScriptEvaluation> SendAsync(Func<Action, Task> post, int browserId, Func<CefFrame?>? getFrame,
            CefFrame? ownedFrame, ScriptContext? expected, TimeSpan? timeout, CancellationToken cancellationToken,
            ScriptMessageKind kind, int size, Action<MessageList, long> write)
        {
            long id = Interlocked.Increment(ref nextId);
            Pending request;
            Timer? timer = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? frameId = expected?.FrameId;
                if (ownedFrame != null && !ownedFrame.TryGetIdentifier(out frameId))
                {
                    throw new InvalidOperationException("The CEF frame is no longer valid.");
                }
                lock (gate)
                {
                    if (!browsers.TryGetValue(browserId, out var browser))
                    {
                        throw new InvalidOperationException($"CEF browser {browserId} is unavailable.");
                    }
                    if (browser.ProtocolError != null) { throw browser.ProtocolError; }
                    frameId ??= browser.MainFrame;
                    if (frameId == null || !browser.Frames.TryGetValue(frameId, out Guid generation) ||
                        (expected.HasValue && generation != expected.Value.Generation))
                    {
                        ownedFrame?.Dispose();
                        return new ScriptEvaluation(false, "Unable to Enter Context", null);
                    }
                    request = new Pending(new ScriptContext(browserId, frameId, generation));
                    pending.Add(id, request);
                }
                if (timeout.HasValue)
                {
                    timer = new Timer(_ => Cancel(), null, timeout.Value, Timeout.InfiniteTimeSpan);
                }
            }
            catch
            {
                lock (gate) { pending.Remove(id); }
                ownedFrame?.Dispose();
                throw;
            }

            using (timer)
            using (cancellationToken.Register(Cancel))
            {
                _ = DispatchAsync();
                return await request.Completion.Task.ConfigureAwait(false);
            }

            async Task DispatchAsync()
            {
                using (ownedFrame)
                {
                    try
                    {
                        if (!request.Completion.Task.IsCompleted)
                        {
                            await post(() =>
                            {
                                using var selected = getFrame?.Invoke();
                                var frame = ownedFrame ?? selected;
                                if (frame == null)
                                {
                                    throw new InvalidOperationException("The browser has no main frame.");
                                }
                                frame.Use(pointer =>
                                {
                                    Send(pointer, id, request, kind, size, write);
                                    return 0;
                                });
                            }).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        Cancel();
                    }
                    catch (Exception error)
                    {
                        lock (gate)
                        {
                            if (pending.Remove(id))
                            {
                                request.Completion.SetException(error);
                            }
                        }
                    }
                }
            }

            void Cancel()
            {
                CefReference? sentFrame = null;
                lock (gate)
                {
                    if (pending.Remove(id))
                    {
                        sentFrame = request.SentFrame;
                        request.SentFrame = null;
                        request.Completion.SetCanceled();
                    }
                }
                if (sentFrame != null) { _ = NotifyCancellationAsync(post, sentFrame, request.Context, id); }
            }
        }

        private unsafe void Send(nint frame, long id, Pending request, ScriptMessageKind kind, int size, Action<MessageList, long> write)
        {
            lock (gate)
            {
                if (request.Completion.Task.IsCompleted)
                {
                    return;
                }
                if (((cef_frame_t*)frame)->is_valid_fn(frame) == 0 ||
                    RendererReadyMessage.FrameIdentifier(frame) != request.Context.FrameId)
                {
                    pending.Remove(id);
                    request.Completion.SetCanceled();
                    return;
                }
                ScriptMessage.Send(frame, cef_process_id_t.PID_RENDERER, kind, request.Context, size, list =>
                {
                    ScriptMessage.WriteRequestId(list, id);
                    write(list, id);
                });
                request.SentFrame = CefReference.Retain(frame);
            }
        }

        private static async Task NotifyCancellationAsync(Func<Action, Task> post, CefReference frame, ScriptContext context, long id)
        {
            using (frame)
            {
                try
                {
                    await post(() => frame.Use(pointer =>
                    {
                        SendCancellation(pointer, context, id);
                        return 0;
                    })).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    CefCallbackObject.Report("Cancel script request", id, error);
                }
            }
        }

        private static unsafe void SendCancellation(nint frame, ScriptContext context, long id)
        {
            if (((cef_frame_t*)frame)->is_valid_fn(frame) != 0)
            {
                ScriptMessage.Send(frame, cef_process_id_t.PID_RENDERER, ScriptMessageKind.Cancel, context, 1,
                    list => ScriptMessage.WriteRequestId(list, id));
            }
        }

        internal unsafe bool OnMessage(nint browser, nint frame, cef_process_id_t source, nint message,
            Action<int, string, bool>? onMainContextChanged = null, Action<nint, nint, bool>? onContext = null, CefPageCallbacks? page = null)
        {
            if (source != cef_process_id_t.PID_RENDERER)
            {
                return false;
            }
            CefThreads.Require(cef_thread_id_t.TID_UI);
            return ScriptMessage.TryRead(browser, frame, message, (kind, context, list) =>
            {
                if (kind is ScriptMessageKind.FocusedNode or ScriptMessageKind.UncaughtException)
                {
                    lock (gate)
                    {
                        if (!browsers.TryGetValue(context.BrowserId, out var owner) ||
                            !owner.Frames.TryGetValue(context.FrameId, out var generation) ||
                            generation != context.Generation) { return; }
                    }
                }
                switch (kind)
                {
                    case ScriptMessageKind.UncaughtException when list.Count > ScriptMessage.HeaderSize &&
                        (list.Count - ScriptMessage.HeaderSize - 1) % 4 == 0:
                        int offset = ScriptMessage.HeaderSize + 1;
                        var stack = new (string, int, int, string)[(list.Count - offset) / 4];
                        for (int i = 0; i < stack.Length; i++, offset += 4)
                        {
                            stack[i] = (list.String(offset), list.Int(offset + 1), list.Int(offset + 2), list.String(offset + 3));
                        }
                        page?.UncaughtException?.Invoke(browser, frame, list.String(ScriptMessage.HeaderSize), stack);
                        break;
                    case ScriptMessageKind.FocusedNode when list.Count > ScriptMessage.HeaderSize &&
                        (list.Count - ScriptMessage.HeaderSize) % 2 == 1:
                        var attributes = new Dictionary<string, string>();
                        for (int i = ScriptMessage.HeaderSize + 1; i < list.Count; i += 2)
                        {
                            attributes[list.String(i)] = list.String(i + 1);
                        }
                        page?.FocusedNode?.Invoke(browser, frame, list.String(ScriptMessage.HeaderSize), attributes);
                        break;
                    case ScriptMessageKind.ContextCreated when list.Count == ScriptMessage.HeaderSize:
                        if (((cef_frame_t*)frame)->is_valid_fn(frame) == 0) { break; }
                        bool isMain = ((cef_frame_t*)frame)->is_main_fn(frame) != 0;
                        if (CreateContext(context, isMain))
                        {
                            if (isMain) { onMainContextChanged?.Invoke(context.BrowserId, context.FrameId, true); }
                            onContext?.Invoke(browser, frame, true);
                        }
                        break;
                    case ScriptMessageKind.ContextReleased when list.Count == ScriptMessage.HeaderSize:
                        if (DropFrame(context.BrowserId, context.FrameId, context.Generation) is bool main)
                        {
                            if (main) { onMainContextChanged?.Invoke(context.BrowserId, context.FrameId, false); }
                            onContext?.Invoke(browser, frame, false);
                        }
                        break;
                    case ScriptMessageKind.JavascriptMessage when list.Count == ScriptMessage.HeaderSize + 1:
                        var binding = CurrentBrowser(context)?.Binding;
                        if (binding != null && page?.JavascriptMessage != null)
                        {
                            string url = CefStrings.TakeUserFree(((cef_frame_t*)frame)->get_url_fn(frame)) ?? string.Empty;
                            if (binding.Settings.Allows(url))
                            {
                                page.JavascriptMessage(browser, frame, ReadValue(context, list, ScriptMessage.HeaderSize));
                            }
                        }
                        break;
                    case ScriptMessageKind.Result when list.Count == ScriptMessage.HeaderSize + 3:
                        Receive(context, list);
                        break;
                    case ScriptMessageKind.Bind when list.Count == ScriptMessage.HeaderSize + 2:
                    case ScriptMessageKind.Invoke when list.Count == ScriptMessage.HeaderSize + 4:
                    case ScriptMessageKind.ObjectsBound when list.Count == ScriptMessage.HeaderSize + 1:
                        OnBindingMessage(frame, kind, context, list);
                        break;
                    default:
                        throw new InvalidOperationException("Invalid CEF script response.");
                }
            });
        }

        // Replayed announcements must not create a second context event.
        private bool CreateContext(ScriptContext context, bool isMain)
        {
            lock (gate)
            {
                if (!browsers.TryGetValue(context.BrowserId, out var browser))
                {
                    return false;
                }
                if (browser.Frames.TryGetValue(context.FrameId, out var old))
                {
                    if (old == context.Generation)
                    {
                        return false;
                    }
                    CancelMatching(context.BrowserId, context.FrameId, old);
                    browser.Binding?.Handler.Retire(context.BrowserId, context.FrameId);
                }
                browser.Frames[context.FrameId] = context.Generation;
                if (isMain)
                {
                    browser.MainFrame = context.FrameId;
                    browser.MainContextReady?.TrySetResult(context);
                    browser.MainContextReady = null;
                }
                return true;
            }
        }

        private bool? DropFrame(int browserId, string frameId, Guid? expectedGeneration = null)
        {
            lock (gate)
            {
                if (!browsers.TryGetValue(browserId, out var browser) ||
                    !browser.Frames.TryGetValue(frameId, out Guid current) ||
                    (expectedGeneration.HasValue && current != expectedGeneration))
                {
                    return null;
                }
                browser.Frames.Remove(frameId);
                CancelMatching(browserId, frameId, current);
                browser.Binding?.Handler.Retire(browserId, frameId);
                if (browser.MainFrame == frameId)
                {
                    browser.MainFrame = null;
                    return true;
                }
                return false;
            }
        }

        private void Receive(ScriptContext context, MessageList list)
        {
            long id = ScriptMessage.ReadRequestId(list);
            Pending request;
            lock (gate)
            {
                if (!pending.TryGetValue(id, out request!) ||
                    request.Context.BrowserId != context.BrowserId || request.Context.FrameId != context.FrameId ||
                    request.Context.Generation != context.Generation)
                {
                    ReleaseUnreadCallbacks(context, list);
                    return;
                }
                pending.Remove(id);
                request.SentFrame?.Dispose();
                try
                {
                    bool success = list.Bool(ScriptMessage.HeaderSize + 1);
                    int value = ScriptMessage.HeaderSize + 2;
                    request.Completion.SetResult(success ? new ScriptEvaluation(true, null, ReadValue(context, list, value)) :
                        new ScriptEvaluation(false, list.String(value), null));
                }
                catch (Exception error)
                {
                    request.Completion.SetException(error);
                }
            }
        }

        internal void CloseBrowser(int browserId, Action<int, string, bool>? mainContextChanged = null)
        {
            string? mainFrame = null;
            lock (gate)
            {
                if (browsers.TryGetValue(browserId, out var state))
                {
                    mainFrame = state.MainFrame;
                    browsers.Remove(browserId);
                    state.MainContextReady?.TrySetCanceled();
                    state.Binding?.Handler.Retire(browserId, null);
                }
                CancelMatching(browserId, null, default);
            }
            if (mainFrame != null)
            {
                mainContextChanged?.Invoke(browserId, mainFrame, false);
            }
        }

        internal void OnFrameConnection(nint browser, nint frame, bool attached, Action<int, string, bool>? mainContextChanged = null)
        {
            int id = CefBrowser.Identifier(browser);
            string? frameId = RendererReadyMessage.FrameIdentifier(frame);
            if (string.IsNullOrEmpty(frameId))
            {
                return;
            }
            if (attached)
            {
                ScriptMessage.Send(frame, cef_process_id_t.PID_RENDERER, ScriptMessageKind.RefreshContext,
                    new ScriptContext(id, frameId!, Guid.Empty));
            }
            else if (DropFrame(id, frameId!) == true)
            {
                mainContextChanged?.Invoke(id, frameId!, false);
            }
        }

        internal void OnRendererTerminated(nint browser, cef_termination_status_t status, int code, string error,
            Action<int, string, bool>? mainContextChanged = null)
        {
            int id = CefBrowser.Identifier(browser);
            string? mainFrame;
            lock (gate)
            {
                if (!browsers.TryGetValue(id, out var state))
                {
                    return;
                }
                mainFrame = state.MainFrame;
                state.MainFrame = null;
                state.Frames.Clear();
                state.MainContextReady?.TrySetCanceled();
                state.MainContextReady = null;
                CancelMatching(id, null, default);
                state.Binding?.Handler.Retire(id, null);
            }
            if (mainFrame != null)
            {
                mainContextChanged?.Invoke(id, mainFrame, false);
            }
            Trace.TraceInformation("CEF renderer for browser {0} terminated ({1}, {2}). {3}", id, status, code, error);
        }

        private void CancelMatching(int browserId, string? frameId, Guid generation)
        {
            var canceled = new List<long>();
            foreach (var pair in pending)
            {
                var context = pair.Value.Context;
                if (context.BrowserId == browserId &&
                    (frameId == null || context.FrameId == frameId && context.Generation == generation))
                {
                    canceled.Add(pair.Key);
                }
            }
            foreach (long id in canceled)
            {
                var request = pending[id];
                pending.Remove(id);
                request.SentFrame?.Dispose();
                request.Completion.SetCanceled();
            }
        }
    }
}
