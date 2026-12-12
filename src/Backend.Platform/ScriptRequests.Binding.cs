using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed partial class ScriptRequests
    {
        private sealed class BindingConnection(ScriptBinding handler, Func<Action, Task> post, Func<string, CefFrame?> getFrame)
        {
            internal ScriptBinding Handler { get; } = handler;
            internal BindingSettings Settings { get; } = handler.Settings;
            internal Func<Action, Task> Post { get; } = post;
            internal Func<string, CefFrame?> GetFrame { get; } = getFrame;
        }

        internal void AttachBinding(int browserId, ScriptBinding binding, Func<Action, Task> post, Func<string, CefFrame?> getFrame)
        {
            lock (gate) { browsers[browserId].Binding = new BindingConnection(binding, post, getFrame); }
        }

        private BrowserContexts? CurrentBrowser(ScriptContext context)
        {
            lock (gate)
            {
                return browsers.TryGetValue(context.BrowserId, out var browser) &&
                       browser.Frames.TryGetValue(context.FrameId, out Guid generation) && generation == context.Generation
                    ? browser : null;
            }
        }

        private object? ReadValue(ScriptContext context, MessageList list, int index)
        {
            var binding = CurrentBrowser(context)?.Binding;
            return ScriptValue.Read(list, index, binding == null ? null : id =>
                binding.Handler.CreateCallback(context, new ScriptCallback(
                    () => CurrentBrowser(context) != null,
                    (timeout, arguments) => SendAsync(binding.Post, context.BrowserId, () => binding.GetFrame(context.FrameId), null,
                        context, timeout, default, ScriptMessageKind.ExecuteCallback, 3, (values, _) =>
                        {
                            ScriptMessage.WriteId(values, ScriptMessage.HeaderSize + 1, id);
                            ScriptValue.Write(values, ScriptMessage.HeaderSize + 2, arguments);
                        }),
                    () => _ = ReplyAsync(binding, context, ScriptMessageKind.ReleaseCallback, id, null))));
        }

        private void ReleaseUnreadCallbacks(ScriptContext context, MessageList list)
        {
            var binding = CurrentBrowser(context)?.Binding;
            if (binding == null || !list.Bool(ScriptMessage.HeaderSize + 1)) { return; }
            ScriptValue.Read(list, ScriptMessage.HeaderSize + 2, id =>
            {
                _ = ReplyAsync(binding, context, ScriptMessageKind.ReleaseCallback, id, null);
                return null!;
            });
        }

        private unsafe void OnBindingMessage(nint frame, ScriptMessageKind kind, ScriptContext context, MessageList list)
        {
            var browser = CurrentBrowser(context);
            if (browser == null) { return; }
            string url = CefStrings.TakeUserFree(((cef_frame_t*)frame)->get_url_fn(frame)) ?? string.Empty;
            var binding = browser.Binding;
            if (binding == null || !binding.Settings.Allows(url))
            {
                if (kind != ScriptMessageKind.ObjectsBound)
                {
                    SendBindingResult(frame, context, ScriptMessage.ReadRequestId(list),
                        new ScriptEvaluation(false, "JavaScript object binding is not enabled for this frame.", null));
                }
                return;
            }

            if (kind == ScriptMessageKind.ObjectsBound)
            {
                var notifications = (List<object?>)ScriptValue.Read(list, ScriptMessage.HeaderSize)!;
                binding.Handler.NotifyBound(notifications.Cast<List<object?>>().Select(item =>
                    Tuple.Create((string)item[0]!, (bool)item[1]!, (bool)item[2]!)).ToList());
                return;
            }

            long id = ScriptMessage.ReadRequestId(list);
            try
            {
                if (kind == ScriptMessageKind.Bind)
                {
                    var names = (List<object?>)ScriptValue.Read(list, ScriptMessage.HeaderSize + 1)!;
                    object objects = binding.Handler.Resolve(url, names.Cast<string>().ToList());
                    SendBindingResult(frame, context, id, new ScriptEvaluation(true, null, objects));
                }
                else
                {
                    long target = ScriptMessage.ReadId(list, ScriptMessage.HeaderSize + 1);
                    string method = list.String(ScriptMessage.HeaderSize + 2);
                    var arguments = (List<object?>)ReadValue(context, list, ScriptMessage.HeaderSize + 3)!;
                    _ = CompleteInvocationAsync(binding, context, id, binding.Handler.InvokeAsync(context.BrowserId,
                        context.FrameId, target, method, arguments.ToArray()));
                }
            }
            catch (Exception error) { SendBindingResult(frame, context, id, new ScriptEvaluation(false, error.Message, null)); }
        }

        private async Task CompleteInvocationAsync(BindingConnection binding, ScriptContext context, long id, Task<object?> invocation)
        {
            ScriptEvaluation result;
            try { result = new ScriptEvaluation(true, null, await invocation.ConfigureAwait(false)); }
            catch (Exception error) { result = new ScriptEvaluation(false, error.Message, null); }
            await ReplyAsync(binding, context, ScriptMessageKind.BindingResult, id, result).ConfigureAwait(false);
        }

        private async Task ReplyAsync(BindingConnection binding, ScriptContext context, ScriptMessageKind kind, long id, ScriptEvaluation? result)
        {
            try
            {
                if (CurrentBrowser(context) == null) { return; }
                await binding.Post(() =>
                {
                    if (CurrentBrowser(context) == null) { return; }
                    using var frame = binding.GetFrame(context.FrameId);
                    frame?.Use(pointer =>
                    {
                        if (result != null) { SendBindingResult(pointer, context, id, result); }
                        else
                        {
                            ScriptMessage.Send(pointer, cef_process_id_t.PID_RENDERER, kind, context, 1,
                                values => ScriptMessage.WriteRequestId(values, id));
                        }
                        return 0;
                    });
                }).ConfigureAwait(false);
            }
            catch (Exception error) { CefCallbackObject.Report("JavaScript binding reply", id, error); }
        }

        private static void SendBindingResult(nint frame, ScriptContext context, long id, ScriptEvaluation result)
        {
            try { Send(result); }
            catch (Exception error) when (result.Success) { Send(new ScriptEvaluation(false, error.Message, null)); }

            void Send(ScriptEvaluation reply) => ScriptMessage.Send(frame, cef_process_id_t.PID_RENDERER,
                ScriptMessageKind.BindingResult, context, 3, values =>
                {
                    ScriptMessage.WriteRequestId(values, id);
                    values.SetBool(ScriptMessage.HeaderSize + 1, reply.Success);
                    ScriptValue.Write(values, ScriptMessage.HeaderSize + 2, reply.Success ? reply.Result : reply.Message);
                });
        }
    }
}
