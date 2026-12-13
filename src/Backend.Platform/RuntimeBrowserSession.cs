using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed class RuntimeBrowserSession
    {
        private readonly CefSession session;
        private readonly string helperPath;
        private readonly ScriptRequests scripts = new ScriptRequests();
        private long nextRequest;

        private RuntimeBrowserSession(CefSession session, Task<ulong> ready, string helperPath)
        {
            this.session = session;
            this.helperPath = helperPath;
            Ready = ready;
        }

        internal Task<ulong> Ready { get; }
        internal CefContextReferences ContextReferences => session.ContextReferences;

        internal static unsafe RuntimeBrowserSession? TryInitialize(string root, ref cef_settings_t settings, Action<Action> dispatch,
            IReadOnlyDictionary<string, string?> switches, nint sandbox, Func<IReadOnlyDictionary<string, string>, string, bool>? relaunch)
        {
            CefLibrary.Load(root);
            using var startup = new CefMainArgs();
            var args = startup.Arguments;
            var ready = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var app = CefApplication.CreateForBrowser(ready, switches, null, relaunch: relaunch);
            var host = new CefHostCallbacks(dispatch, () => Array.Empty<int>(), 0, 0, null);
            if (sandbox != 0 && NativeMethods.cef_execute_process((nint)(&args), 0, sandbox) != -1)
            {
                throw new InvalidOperationException("CEF subprocess attempted to initialize the browser.");
            }
            var session = CefSession.TryInitialize(root, ref args, ref settings, host, app, sandbox);
            if (session == null) { return null; }
            fixed (cef_settings_t* native = &settings)
            {
                return new RuntimeBrowserSession(session, ready.Task, sandbox == 0 ? CefStrings.Read(&native->browser_subprocess_path) : System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName);
            }
        }

        internal async Task CreateAsync(cef_window_info_t window, cef_browser_settings_t settings, string url,
            string windowName, CefBrowserCallbacks callbacks, Action<int, int> rendererReady,
            Action<int, string, bool> mainContextChanged, Action<nint, nint, bool> onContext, ScriptBinding binding, CefReference? requestContext)
        {
            using var context = requestContext;
            await Ready.ConfigureAwait(false);
            await Post(() => Create(window, settings, url, windowName, callbacks, rendererReady, mainContextChanged, onContext, binding, context))
                .ConfigureAwait(false);
        }

        private unsafe void Create(cef_window_info_t window, cef_browser_settings_t settings, string url, string windowName,
            CefBrowserCallbacks callbacks, Action<int, int> rendererReady, Action<int, string, bool> mainContextChanged, Action<nint, nint, bool> onContext,
            ScriptBinding binding, CefReference? requestContext)
        {
            try
            {
                if (!string.IsNullOrEmpty(windowName))
                {
                    CefStrings.CopyTo(windowName, &window.window_name);
                }
                var opened = callbacks.Opened;
                callbacks.Opened = id =>
                {
                    scripts.OpenBrowser(id);
                    scripts.AttachBinding(id, binding, Post, frame => session.GetBrowser(id).GetFrame(frame));
                    opened?.Invoke(id);
                };
                var closed = callbacks.Closed;
                callbacks.Closed = id =>
                {
                    scripts.CloseBrowser(id, mainContextChanged);
                    closed?.Invoke(id);
                };
                callbacks.FrameConnection = (browser, frame, attached) => scripts.OnFrameConnection(browser, frame, attached, mainContextChanged);
                callbacks.RendererTerminated = (browser, status, code, error) =>
                    scripts.OnRendererTerminated(browser, status, code, error, mainContextChanged);
                using var extraInfo = binding.Settings.CreateExtraInfo();
                session.CreateBrowser(ref window, ref settings, url, callbacks, (browser, frame, source, message) =>
                {
                    try
                    {
                        if (!RendererReadyMessage.TryReadFromRenderer(browser, frame, source, message, out int pid))
                        {
                            return scripts.OnMessage(browser, frame, source, message, mainContextChanged, onContext);
                        }
                        rendererReady(CefBrowser.Identifier(browser), pid);
                    }
                    catch (InvalidOperationException error)
                    {
                        var failure = new InvalidOperationException($"CEF renderer at '{helperPath}' ({NativeMethods.Rid}): {error.Message}", error);
                        scripts.RejectRenderer(CefBrowser.Identifier(browser), failure);
                        Trace.TraceError(failure.Message);
                    }
                    return true;
                }, extraInfo, requestContext);
            }
            finally
            {
                NativeMethods.cef_string_utf16_clear((nint)(&window.window_name));
            }
        }

        internal CefBrowser GetBrowser(int id) => session.GetBrowser(id);
        internal Task<ScriptEvaluation> EvaluateAsync(int browserId, CefFrame frame, string script, string scriptUrl,
            int startLine, TimeSpan? timeout, bool useIife) =>
            scripts.EvaluateAsync(Post, browserId, null, frame, script, scriptUrl, startLine, timeout, useIife);

        internal Task CloseAsync(int id) => session.CloseBrowserAsync(id);
        internal Task StopAsync(TimeSpan timeout) => session.StopAsync(timeout);

        internal Task Post(Action action) => session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, action);
    }
}
