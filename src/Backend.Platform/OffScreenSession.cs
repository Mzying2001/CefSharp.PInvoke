using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal readonly record struct RendererReady(int BrowserId, string FrameId, int ProcessId);

    internal sealed class OffScreenSession
    {
        private readonly CefSession session;
        private readonly ScriptRequests scripts;
        private long nextRequest;

        private OffScreenSession(CefSession session, Task<ulong> ready, ScriptRequests scripts)
        {
            this.session = session;
            this.scripts = scripts;
            UiReady = ready;
        }

        internal Task<ulong> UiReady { get; }

        internal static unsafe OffScreenSession Initialize(CefHostCallbacks host, string profilePath,
            string logPath, string? helperPath, Action<RendererReady> onRendererReady, Action<Exception> onRendererError,
            IReadOnlyDictionary<string, string?>? switches = null, bool? noSandbox = null, MacMessageLoop? macLoop = null,
            IReadOnlyDictionary<string, cef_scheme_options_t>? schemes = null)
        {
            bool mac = OperatingSystem.IsMacOS();
            string root = CefProcess.InstallationRoot;
            nint sandbox = 0;
#if CEF_WINDOWS
            sandbox = WindowsSandbox.GetInfo();
            if (sandbox != 0)
            {
                if (noSandbox == true) { throw new InvalidOperationException("The bootstrap requires sandboxed children."); }
                helperPath = null;
                noSandbox = false;
            }
#endif
            if (helperPath != null)
            {
                helperPath = Path.GetFullPath(helperPath);
                CefDeployment.Check(root, helperPath);
            }
            else if (mac)
            {
                string role = Path.GetFileName(Environment.ProcessPath) + " Helper (Renderer)";
                CefDeployment.Check(Path.Combine(root, "Chromium Embedded Framework.framework", "Resources"),
                    Path.Combine(root, role + ".app", "Contents", "MacOS", role));
            }

            CefLibrary.Load(root);
            var scripts = new ScriptRequests();
            var ready = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var app = CefApplication.CreateForBrowser(ready, switches, macLoop == null ? null : macLoop.Schedule, schemes);
            var startup = new CefMainArgs();
            var args = startup.Arguments;
            var settings = new cef_settings_t
            {
                no_sandbox = (noSandbox ?? !mac) ? 1 : 0,
                multi_threaded_message_loop = mac ? 0 : 1,
                external_message_pump = macLoop == null ? 0 : 1,
                windowless_rendering_enabled = 1
            };
            try
            {
                if (helperPath != null)
                {
                    CefStrings.CopyTo(helperPath, &settings.browser_subprocess_path);
                }
                if (mac)
                {
                    CefStrings.CopyTo(Path.GetFullPath(Path.Combine(root, "../..")), &settings.main_bundle_path);
                    CefStrings.CopyTo(Path.Combine(root, "Chromium Embedded Framework.framework"), &settings.framework_dir_path);
                }
                else
                {
                    CefStrings.CopyTo(root, &settings.resources_dir_path);
                    CefStrings.CopyTo(Path.Combine(root, "locales"), &settings.locales_dir_path);
                }
                CefStrings.CopyTo(Path.GetFullPath(profilePath), &settings.root_cache_path);
                CefStrings.CopyTo(Path.GetFullPath(logPath), &settings.log_file);

                var opened = host.BrowserOpened;
                host.BrowserOpened = id =>
                {
                    scripts.OpenBrowser(id);
                    opened?.Invoke(id);
                };
                var closed = host.BrowserClosed;
                host.BrowserClosed = id =>
                {
                    scripts.CloseBrowser(id);
                    closed?.Invoke(id);
                };
                host.FrameConnection = (browser, frame, attached) => scripts.OnFrameConnection(browser, frame, attached);
                var terminated = host.RendererTerminated;
                host.RendererTerminated = (browser, status, code, error) =>
                {
                    scripts.OnRendererTerminated(browser, status, code, error);
                    terminated?.Invoke(browser, status, code, error);
                };
                var session = CefSession.TryInitialize(root, ref args, ref settings, host, app, sandbox, message: OnProcessMessage,
                    afterShutdown: () =>
                    {
                        macLoop?.Pause();
                        startup.Dispose();
                    }) ?? throw new InvalidOperationException($"CEF initialization returned false. Exit code {NativeMethods.cef_get_exit_code()}.");
                macLoop?.Start();
                return new OffScreenSession(session, ready.Task, scripts);
            }
            catch
            {
                startup.Dispose();
                throw;
            }
            finally
            {
                NativeMethods.cef_string_utf16_clear((nint)(&settings.log_file));
                NativeMethods.cef_string_utf16_clear((nint)(&settings.root_cache_path));
                NativeMethods.cef_string_utf16_clear((nint)(&settings.locales_dir_path));
                NativeMethods.cef_string_utf16_clear((nint)(&settings.resources_dir_path));
                NativeMethods.cef_string_utf16_clear((nint)(&settings.browser_subprocess_path));
                NativeMethods.cef_string_utf16_clear((nint)(&settings.main_bundle_path));
                NativeMethods.cef_string_utf16_clear((nint)(&settings.framework_dir_path));
            }

            bool OnProcessMessage(nint browser, nint frame, cef_process_id_t source, nint message)
            {
                try
                {
                    if (!RendererReadyMessage.TryReadFromRenderer(browser, frame, source, message, out int processId))
                    {
                        return scripts.OnMessage(browser, frame, source, message);
                    }
                    if (processId == Environment.ProcessId)
                    {
                        throw new InvalidOperationException("The CEF renderer handshake has an invalid frame or renderer process.");
                    }
                    onRendererReady(new RendererReady(CefBrowser.Identifier(browser),
                        RendererReadyMessage.FrameIdentifier(frame)!, processId));
                }
                catch (InvalidOperationException error)
                {
                    scripts.RejectRenderer(CefBrowser.Identifier(browser), error);
                    onRendererError(new InvalidOperationException(
                        $"CEF renderer at '{helperPath ?? root}' ({NativeMethods.Rid}): {error.Message}", error));
                }
                return true;
            }
        }

        internal CefContextReferences ContextReferences => session.ContextReferences;

        internal async Task<int> CreateOffScreenBrowserAsync(string url, Action<int>? register = null, ScriptBinding? binding = null,
            CefReference? requestContext = null, CefGetResourceRequestHandler? resources = null,
            CefBeforeBrowse? beforeBrowse = null, CefDownloadCallbacks? download = null)
        {
            using var context = requestContext;
            await UiReady.ConfigureAwait(false);
            int browserId = 0;
            await session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, () =>
            {
                var window = new cef_window_info_t { windowless_rendering_enabled = 1 };
                var settings = new cef_browser_settings_t { background_color = 0xffffffff };
                using var extraInfo = binding?.Settings.CreateExtraInfo();
                browserId = session.CreateBrowser(ref window, ref settings, url, extraInfo: extraInfo, requestContext: context,
                    resourceRequestHandler: resources, beforeBrowse: beforeBrowse, download: download);
                if (binding != null)
                {
                    int id = browserId;
                    scripts.AttachBinding(id, binding, Post, frame => session.GetBrowser(id).GetFrame(frame));
                }
                register?.Invoke(browserId);
            }).ConfigureAwait(false);
            return browserId;
        }

        internal Task StopAsync(TimeSpan timeout) => session.StopAsync(timeout);

        internal Task CloseBrowserAsync(int browserId) => session.CloseBrowserAsync(browserId);

        internal Task StartDownloadAsync(int browserId, string url) => Post(() => session.GetBrowser(browserId).UseHost(host =>
        {
            CefBrowser.StartDownload(host, url);
            return 0;
        }));

        internal Task<string> ExecuteDevToolsMethodAsync(CefDevToolsSession tools, int browserId, string method, string? parameters,
            TimeSpan timeout, CancellationToken token) =>
            tools.ExecuteAsync(Post, () => session.GetBrowser(browserId), method, parameters, timeout, token);
        internal int PendingScriptCount => scripts.PendingCount;

        internal Task<ScriptEvaluation> EvaluateAsync(int browserId, string script, TimeSpan? timeout,
            bool useIife, CancellationToken cancellationToken = default) =>
            scripts.EvaluateAsync(Post, browserId, () => session.GetBrowser(browserId).GetMainFrame(),
                null, script, "about:blank", 1, timeout, useIife, cancellationToken);

        internal async Task<ScriptEvaluation> EvaluateWhenReadyAsync(int browserId, string script, TimeSpan? timeout,
            bool useIife, TimeSpan contextTimeout, CancellationToken cancellationToken)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout.HasValue) { deadline.CancelAfter(timeout.Value); }

            ScriptContext context;
            try
            {
                // Navigation completion and renderer context creation arrive through separate callbacks.
                var ready = scripts.WaitForMainContextAsync(browserId);
                context = timeout.HasValue
                    ? await ready.WaitAsync(deadline.Token).ConfigureAwait(false)
                    : await ready.WaitAsync(contextTimeout, deadline.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return new ScriptEvaluation(false, "Unable to Enter Context", null);
            }
            return await scripts.EvaluateAsync(Post, browserId, () => session.GetBrowser(browserId).GetMainFrame(),
                null, script, "about:blank", 1, null, useIife, deadline.Token, context).ConfigureAwait(false);
        }

        internal unsafe Task ClickAsync(int browserId, int x, int y) => Post(() => session.GetBrowser(browserId).UseHost(host =>
        {
            var mouse = new cef_mouse_event_t { x = x, y = y };
            var browser = (cef_browser_host_t*)host;
            browser->send_mouse_move_event_fn(host, (nint)(&mouse), 0);
            browser->send_mouse_click_event_fn(host, (nint)(&mouse), cef_mouse_button_type_t.MBT_LEFT, 0, 1);
            browser->send_mouse_click_event_fn(host, (nint)(&mouse), cef_mouse_button_type_t.MBT_LEFT, 1, 1);
            return 0;
        }));

        internal Task LoadAsync(int browserId, string url) => Post(() =>
        {
            using var frame = session.GetBrowser(browserId).GetMainFrame();
            if (frame == null)
            {
                throw new InvalidOperationException("The browser has no main frame.");
            }
            frame.Load(url);
        });

        internal async Task<byte[]> CaptureScreenshotAsync(int browserId, string format, int? quality = null,
            ScreenshotClip? clip = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = new CefScreenshotRequest(cancellationToken);
            await Post(() => request.Start(session.GetBrowser(browserId), format, quality, clip)).ConfigureAwait(false);
            try
            {
                return await request.Result.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is TimeoutException || error is OperationCanceledException)
            {
                try
                {
                    await Post(request.Cancel).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // During shutdown the browser's close callback releases the observer.
                }
                throw;
            }
        }

        internal Task Post(Action action) => session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, action);
    }
}
