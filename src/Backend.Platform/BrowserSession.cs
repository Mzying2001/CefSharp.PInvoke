using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed record BrowserFonts(
        string StandardFontFamily,
        string FixedFontFamily,
        string SerifFontFamily,
        string SansSerifFontFamily,
        string CursiveFontFamily,
        string FantasyFontFamily,
        string DefaultEncoding);

    internal sealed partial class BrowserSession
    {
        private readonly CefSession session;
        private readonly string helperPath;
        private readonly ScriptRequests scripts = new ScriptRequests();
        private readonly CefHostCallbacks host;
        private long nextRequest;

        private BrowserSession(CefSession session, Task<ulong> ready, string helperPath, CefHostCallbacks host)
        {
            this.session = session;
            this.host = host;
            this.helperPath = helperPath;
            Ready = ready;
        }

        internal Task<ulong> Ready { get; }
        internal CefContextReferences ContextReferences => session.ContextReferences;

        internal static unsafe BrowserSession? TryInitialize(string root, ref cef_settings_t settings, CefHostCallbacks host,
            IReadOnlyDictionary<string, string?>? switches, nint sandbox, Func<IReadOnlyDictionary<string, string>, string, bool>? relaunch,
            MacMessageLoop? macLoop = null, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes = null,
            Action<nint, Dictionary<string, cef_scheme_options_t>>? register = null, Action<long>? schedule = null,
            bool processExecuted = false, Func<string, string, string>? mergeFeatures = null)
        {
            CefLibrary.Load(root);
            var ready = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<long>? dispatch = schedule;
            if (macLoop != null)
            {
                // AppKit must always be woken, even when the application also observes scheduling.
                dispatch = macLoop.Schedule;
                dispatch += schedule;
            }
            using var app = CefApplication.CreateForBrowser(ready, switches, dispatch, schemes, relaunch, register, mergeFeatures);
            var startup = new CefMainArgs();
            CefSession? session = null;
            try
            {
                var args = startup.Arguments;
                if (!processExecuted && sandbox != 0 && NativeMethods.cef_execute_process((nint)(&args), 0, sandbox) != -1)
                {
                    throw new InvalidOperationException("CEF subprocess attempted to initialize the browser.");
                }
                session = CefSession.TryInitialize(root, ref args, ref settings, host, app, sandbox, () =>
                {
                    macLoop?.Pause();
                    startup.Dispose();
                });
                if (session == null) { return null; }
                macLoop?.Start();
                fixed (cef_settings_t* native = &settings)
                {
                    string helper = CefStrings.Read(&native->browser_subprocess_path);
                    return new BrowserSession(session, ready.Task, string.IsNullOrEmpty(helper) ? Environment.ProcessPath ?? root : helper, host);
                }
            }
            finally
            {
                // Linux argv must remain alive until cef_shutdown.
                if (session == null) { startup.Dispose(); }
            }
        }

        internal async Task<int> CreateAsync(cef_window_info_t window, cef_browser_settings_t settings, string url,
            string windowName, CefBrowserCallbacks callbacks, Action<RendererReady> rendererReady, Action<Exception> rendererError,
            Action<int, string, bool>? mainContextChanged, Action<nint, nint, bool>? onContext, ScriptBinding? binding, CefReference? requestContext,
            Action<int>? register = null, BrowserFonts? fonts = null)
        {
            using var context = requestContext;
#if !CEF_WINDOWS
            if (window.windowless_rendering_enabled == 0)
            {
                throw new PlatformNotSupportedException("Only windowless browsers are supported on " + NativeMethods.Rid + ".");
            }
#endif
            await Ready.ConfigureAwait(false);
            int id = 0;
            await Post(() =>
            {
                id = Create(window, settings, url, windowName, callbacks, rendererReady, rendererError,
                    mainContextChanged, onContext, binding, context, fonts);
                register?.Invoke(id);
            }).ConfigureAwait(false);
            return id;
        }

        private unsafe int Create(cef_window_info_t window, cef_browser_settings_t settings, string url, string windowName,
            CefBrowserCallbacks callbacks, Action<RendererReady> rendererReady, Action<Exception> rendererError,
            Action<int, string, bool>? mainContextChanged, Action<nint, nint, bool>? onContext,
            ScriptBinding? binding, CefReference? requestContext, BrowserFonts? fonts)
        {
            try
            {
                if (!string.IsNullOrEmpty(windowName))
                {
                    CefStrings.CopyTo(windowName, &window.window_name);
                }
                if (fonts != null)
                {
                    CefStrings.CopyTo(fonts.StandardFontFamily, &settings.standard_font_family);
                    CefStrings.CopyTo(fonts.FixedFontFamily, &settings.fixed_font_family);
                    CefStrings.CopyTo(fonts.SerifFontFamily, &settings.serif_font_family);
                    CefStrings.CopyTo(fonts.SansSerifFontFamily, &settings.sans_serif_font_family);
                    CefStrings.CopyTo(fonts.CursiveFontFamily, &settings.cursive_font_family);
                    CefStrings.CopyTo(fonts.FantasyFontFamily, &settings.fantasy_font_family);
                    CefStrings.CopyTo(fonts.DefaultEncoding, &settings.default_encoding);
                }
                var message = Connect(callbacks, rendererReady, rendererError, mainContextChanged, onContext, binding);
                using var extraInfo = binding?.Settings.CreateExtraInfo();
                return session.CreateBrowser(ref window, ref settings, url, callbacks, message, extraInfo, requestContext);
            }
            finally
            {
                NativeMethods.cef_string_utf16_clear((nint)(&window.window_name));
                if (fonts != null)
                {
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.standard_font_family));
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.fixed_font_family));
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.serif_font_family));
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.sans_serif_font_family));
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.cursive_font_family));
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.fantasy_font_family));
                    NativeMethods.cef_string_utf16_clear((nint)(&settings.default_encoding));
                }
            }
        }

        internal CefReference CreatePopupClient(CefBrowserCallbacks callbacks, Action<int, string, bool> mainContextChanged,
            Action<nint, nint, bool> onContext, ScriptBinding binding) =>
            session.CreateClient(callbacks, Connect(callbacks, _ => { }, error => System.Diagnostics.Trace.TraceError(error.Message),
                mainContextChanged, onContext, binding));

        private CefMessageHandler Connect(CefBrowserCallbacks callbacks, Action<RendererReady> rendererReady,
            Action<Exception> rendererError, Action<int, string, bool>? mainContextChanged,
            Action<nint, nint, bool>? onContext, ScriptBinding? binding)
        {
            var opened = callbacks.Opened;
            callbacks.Opened = id =>
            {
                scripts.OpenBrowser(id);
                if (binding != null)
                {
                    scripts.AttachBinding(id, binding, Post, frame => session.GetBrowser(id).GetFrame(frame));
                }
                opened?.Invoke(id);
            };
            var closed = callbacks.Closed;
            callbacks.Closed = id =>
            {
                scripts.CloseBrowser(id, mainContextChanged);
                closed?.Invoke(id);
            };
            var connection = callbacks.FrameConnection;
            callbacks.FrameConnection = (browser, frame, attached) =>
            {
                scripts.OnFrameConnection(browser, frame, attached, mainContextChanged);
                connection?.Invoke(browser, frame, attached);
            };
            var terminated = callbacks.RendererTerminated;
            callbacks.RendererTerminated = (browser, status, code, error) =>
            {
                scripts.OnRendererTerminated(browser, status, code, error, mainContextChanged);
                terminated?.Invoke(browser, status, code, error);
            };
            return (browser, frame, source, message) =>
            {
                try
                {
                    if (!RendererReadyMessage.TryReadFromRenderer(browser, frame, source, message, out int pid))
                    {
                        return scripts.OnMessage(browser, frame, source, message, mainContextChanged, onContext, callbacks.Page);
                    }
                    if (pid == Environment.ProcessId)
                    {
                        throw new InvalidOperationException("The CEF renderer handshake has an invalid frame or renderer process.");
                    }
                    rendererReady(new RendererReady(CefBrowser.Identifier(browser), RendererReadyMessage.FrameIdentifier(frame)!, pid));
                }
                catch (InvalidOperationException error)
                {
                    var failure = new InvalidOperationException($"CEF renderer at '{helperPath}' ({NativeMethods.Rid}): {error.Message}", error);
                    scripts.RejectRenderer(CefBrowser.Identifier(browser), failure);
                    rendererError(failure);
                }
                return true;
            };
        }

        internal CefBrowser GetBrowser(int id) => session.GetBrowser(id);
        internal Task<ScriptEvaluation> EvaluateAsync(int browserId, CefFrame frame, string script, string scriptUrl,
            int startLine, TimeSpan? timeout, bool useIife) =>
            scripts.EvaluateAsync(Post, browserId, null, frame, script, scriptUrl, startLine, timeout, useIife);

        internal Task CloseBrowserAsync(int id) => session.CloseBrowserAsync(id);
        internal void StopAfterLoop() => session.StopAfterLoop();

        internal Task StopAsync(TimeSpan timeout) => session.StopAsync(timeout);

        internal Task Post(Action action) => session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, action);
    }
}
