using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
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

    internal sealed class ScriptRequests
    {
        private sealed class Pending
        {
            internal ScriptContext Context;
            internal readonly TaskCompletionSource<ScriptEvaluation> Completion =
                new TaskCompletionSource<ScriptEvaluation>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object gate = new object();
        private readonly Dictionary<long, Pending> pending = new Dictionary<long, Pending>();
        private readonly Dictionary<int, Dictionary<string, Guid>> contexts = new Dictionary<int, Dictionary<string, Guid>>();
        private long nextId;

        internal async Task<ScriptEvaluation> EvaluateAsync(Func<Action, Task> post, int browserId,
            Func<CefFrame?> getFrame, CefFrame? ownedFrame, string script, string scriptUrl, int startLine,
            TimeSpan? timeout, bool useIife, CancellationToken cancellationToken = default)
        {
            var request = new Pending();
            long id = Interlocked.Increment(ref nextId);
            Timer? timer = null;
            try
            {
                if (timeout.HasValue)
                {
                    timer = new Timer(_ => Cancel(), null, timeout.Value, Timeout.InfiniteTimeSpan);
                }
            }
            catch
            {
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
                        await post(() =>
                        {
                            if (request.Completion.Task.IsCompleted)
                            {
                                return;
                            }
                            using var selected = ownedFrame == null ? getFrame() : null;
                            var frame = ownedFrame ?? selected;
                            if (frame == null)
                            {
                                throw new InvalidOperationException("The browser has no main frame.");
                            }
                            frame.Use(pointer =>
                            {
                                Send(pointer, browserId, id, request, script, scriptUrl, startLine, useIife);
                                return 0;
                            });
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Cancel();
                    }
                    catch (Exception error)
                    {
                        lock (gate)
                        {
                            pending.Remove(id);
                            request.Completion.TrySetException(error);
                        }
                    }
                }
            }

            void Cancel()
            {
                lock (gate)
                {
                    pending.Remove(id);
                    request.Completion.TrySetCanceled();
                }
            }
        }

        private unsafe void Send(nint frame, int browserId, long id, Pending request, string script, string scriptUrl,
            int startLine, bool useIife)
        {
            if (((cef_frame_t*)frame)->is_valid_fn(frame) == 0)
            {
                throw new InvalidOperationException("The CEF frame is no longer valid.");
            }
            string frameId = RendererReadyMessage.FrameIdentifier(frame) ??
                throw new InvalidOperationException("The CEF frame has no identifier.");
            lock (gate)
            {
                if (request.Completion.Task.IsCompleted)
                {
                    return;
                }
                if (!contexts.TryGetValue(browserId, out var frames) || !frames.TryGetValue(frameId, out Guid generation))
                {
                    request.Completion.SetResult(new ScriptEvaluation(false, "Unable to Enter Context", null));
                    return;
                }
                request.Context = new ScriptContext(browserId, frameId, generation);
                pending.Add(id, request);
                if (useIife)
                {
                    script = "(function() { let cefSharpInternalCallbackId = " + id.ToString(CultureInfo.InvariantCulture) +
                        "; " + script + " })();";
                }
                ScriptMessage.Send(frame, cef_process_id_t.PID_RENDERER, ScriptMessageKind.Evaluate, request.Context, 4, list =>
                {
                    ScriptMessage.WriteRequestId(list, id);
                    list.SetString(ScriptMessage.HeaderSize + 1, script);
                    list.SetString(ScriptMessage.HeaderSize + 2, scriptUrl);
                    list.SetInt(ScriptMessage.HeaderSize + 3, startLine);
                });
            }
        }

        internal unsafe bool OnMessage(nint browser, nint frame, cef_process_id_t source, nint message,
            Action<string, bool>? onMainContextChanged = null)
        {
            if (source != cef_process_id_t.PID_RENDERER)
            {
                return false;
            }
            CefThreads.Require(cef_thread_id_t.TID_UI);
            return ScriptMessage.TryRead(browser, frame, message, (kind, context, list) =>
            {
                switch (kind)
                {
                    case ScriptMessageKind.ContextCreated when list.Count == ScriptMessage.HeaderSize:
                        if (((cef_frame_t*)frame)->is_valid_fn(frame) != 0 && CreateContext(context) &&
                            ((cef_frame_t*)frame)->is_main_fn(frame) != 0)
                        {
                            onMainContextChanged?.Invoke(context.FrameId, true);
                        }
                        break;
                    case ScriptMessageKind.ContextReleased when list.Count == ScriptMessage.HeaderSize:
                        if (ReleaseContext(context) && ((cef_frame_t*)frame)->is_main_fn(frame) != 0)
                        {
                            onMainContextChanged?.Invoke(context.FrameId, false);
                        }
                        break;
                    case ScriptMessageKind.Result when list.Count == ScriptMessage.HeaderSize + 3:
                        Receive(context, list);
                        break;
                    default:
                        throw new InvalidOperationException("Invalid CEF script response.");
                }
            });
        }

        private bool CreateContext(ScriptContext context)
        {
            lock (gate)
            {
                if (!contexts.TryGetValue(context.BrowserId, out var frames))
                {
                    frames = new Dictionary<string, Guid>(StringComparer.Ordinal);
                    contexts.Add(context.BrowserId, frames);
                }
                if (frames.TryGetValue(context.FrameId, out var old))
                {
                    if (old == context.Generation)
                    {
                        return false;
                    }
                    CancelMatching(context.BrowserId, context.FrameId, old);
                }
                frames[context.FrameId] = context.Generation;
                return true;
            }
        }

        private bool ReleaseContext(ScriptContext context)
        {
            lock (gate)
            {
                if (!contexts.TryGetValue(context.BrowserId, out var frames) ||
                    !frames.TryGetValue(context.FrameId, out Guid current) || current != context.Generation)
                {
                    return false;
                }
                frames.Remove(context.FrameId);
                CancelMatching(context.BrowserId, context.FrameId, current);
                return true;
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
                    return;
                }
                pending.Remove(id);
                try
                {
                    bool success = list.Bool(ScriptMessage.HeaderSize + 1);
                    int value = ScriptMessage.HeaderSize + 2;
                    request.Completion.SetResult(success ? new ScriptEvaluation(true, null, ScriptValue.Read(list, value)) :
                        new ScriptEvaluation(false, list.String(value), null));
                }
                catch (Exception error)
                {
                    request.Completion.SetException(error);
                }
            }
        }

        internal void CloseBrowser(int browserId)
        {
            lock (gate)
            {
                contexts.Remove(browserId);
                CancelMatching(browserId, null, default);
            }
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
                request.Completion.SetCanceled();
            }
        }
    }
}
