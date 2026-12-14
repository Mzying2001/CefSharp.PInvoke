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

    internal sealed partial class BrowserSession
    {
        private Action<RendererReady>? onRendererReady;
        private Action<Exception>? onRendererError;

        internal static unsafe BrowserSession InitializeOffScreen(CefHostCallbacks host, string profilePath,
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

                var result = TryInitialize(root, ref settings, host, switches, sandbox, null, macLoop, schemes)
                    ?? throw new InvalidOperationException($"CEF initialization returned false. Exit code {NativeMethods.cef_get_exit_code()}.");
                result.onRendererReady = onRendererReady;
                result.onRendererError = onRendererError;
                return result;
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
        }

        internal Task<int> CreateOffScreenBrowserAsync(string url, Action<int>? register = null, ScriptBinding? binding = null,
            CefReference? requestContext = null, CefGetResourceRequestHandler? resources = null,
            CefBeforeBrowse? beforeBrowse = null, CefDownloadCallbacks? download = null)
        {
            var callbacks = new CefBrowserCallbacks(host.Width, host.Height)
            {
                Paint = host.Paint, ScaleFactor = host.ScaleFactor, Navigation = host.Navigation,
                Opened = host.BrowserOpened, Closed = host.BrowserClosed, Popup = host.Popup,
                FrameConnection = host.FrameConnection, RendererTerminated = host.RendererTerminated,
                ResourceRequestHandler = resources, BeforeBrowse = beforeBrowse, Download = download
            };
            var window = new cef_window_info_t { windowless_rendering_enabled = 1 };
            var settings = new cef_browser_settings_t { background_color = 0xffffffff };
            return CreateAsync(window, settings, url, string.Empty, callbacks, onRendererReady!, onRendererError!,
                null, null, binding, requestContext, register);
        }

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
    }
}
