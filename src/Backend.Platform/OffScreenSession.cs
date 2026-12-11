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
        private long nextRequest;

        private OffScreenSession(CefSession session, Task<ulong> ready)
        {
            this.session = session;
            UiReady = ready;
        }

        internal Task<ulong> UiReady { get; }

        internal static unsafe OffScreenSession Initialize(CefHostCallbacks host, string profilePath,
            string logPath, string? helperPath, Action<RendererReady> onRendererReady, Action<Exception> onRendererError,
            IReadOnlyList<(string Name, string? Value)>? switches = null, bool? noSandbox = null, MacMessageLoop? macLoop = null,
            bool ignoreCommandLine = false)
        {
            bool mac = OperatingSystem.IsMacOS();
            string root = CefProcess.InstallationRoot;
            if (helperPath != null)
            {
                helperPath = Path.GetFullPath(helperPath);
                if (!File.Exists(helperPath))
                {
                    throw new FileNotFoundException($"The {NativeMethods.Rid} CEF subprocess apphost is missing: '{helperPath}'.", helperPath);
                }
            }

            CefLibrary.Load(root);
            var ready = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var app = CefApplication.CreateForBrowser(ready, switches, macLoop == null ? null : macLoop.Schedule);
            var startup = new CefMainArgs();
            var args = startup.Arguments;
            var settings = new cef_settings_t
            {
                no_sandbox = (noSandbox ?? !mac) ? 1 : 0,
                multi_threaded_message_loop = mac ? 0 : 1,
                external_message_pump = macLoop == null ? 0 : 1,
                command_line_args_disabled = ignoreCommandLine ? 1 : 0,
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

                var session = CefSession.Initialize(root, ref args, ref settings, host, app, message: OnProcessMessage,
                    afterShutdown: () =>
                    {
                        macLoop?.Pause();
                        startup.Dispose();
                    });
                macLoop?.Start();
                return new OffScreenSession(session, ready.Task);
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
                if (source != cef_process_id_t.PID_RENDERER || ((cef_frame_t*)frame)->is_main_fn(frame) == 0)
                {
                    return false;
                }
                try
                {
                    if (!RendererReadyMessage.TryRead(message, out int processId))
                    {
                        return false;
                    }
                    string frameId = CefStrings.TakeUserFree(((cef_frame_t*)frame)->get_identifier_fn(frame)) ?? string.Empty;
                    if (frameId.Length == 0 || processId == Environment.ProcessId)
                    {
                        throw new InvalidOperationException("The CEF renderer handshake has an invalid frame or renderer process.");
                    }
                    onRendererReady(new RendererReady(CefBrowser.Identifier(browser), frameId, processId));
                }
                catch (InvalidOperationException error)
                {
                    onRendererError(error);
                }
                return true;
            }
        }

        internal async Task<int> CreateOffScreenBrowserAsync(string url, Action<int>? register = null)
        {
            await UiReady.ConfigureAwait(false);
            int browserId = 0;
            await session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, () =>
            {
                var window = new cef_window_info_t { windowless_rendering_enabled = 1 };
                var settings = new cef_browser_settings_t { background_color = 0xffffffff };
                browserId = session.CreateBrowser(ref window, ref settings, url);
                register?.Invoke(browserId);
            }).ConfigureAwait(false);
            return browserId;
        }

        internal Task StopAsync(TimeSpan timeout) => session.StopAsync(timeout);

        internal Task CloseBrowserAsync(int browserId) => session.CloseBrowserAsync(browserId);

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
            var request = new CefScreenshotRequest();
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

        private Task Post(Action action) => session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, action);
    }
}
