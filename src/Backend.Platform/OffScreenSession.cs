using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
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

        internal static unsafe OffScreenSession InitializeUnsandboxed(CefHostCallbacks host, string profilePath,
            string logPath, string? helperPath, Action<RendererReady> onRendererReady, Action<Exception> onRendererError)
        {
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
            using var app = CefApplication.CreateForBrowser(ready);
            var startup = new CefMainArgs();
            var args = startup.Arguments;
            var settings = new cef_settings_t
            {
                no_sandbox = 1,
                multi_threaded_message_loop = 1,
                windowless_rendering_enabled = 1
            };
            try
            {
                if (helperPath != null)
                {
                    CefStrings.CopyTo(helperPath, &settings.browser_subprocess_path);
                }
                CefStrings.CopyTo(root, &settings.resources_dir_path);
                CefStrings.CopyTo(Path.Combine(root, "locales"), &settings.locales_dir_path);
                CefStrings.CopyTo(Path.GetFullPath(profilePath), &settings.root_cache_path);
                CefStrings.CopyTo(Path.GetFullPath(logPath), &settings.log_file);

                var session = CefSession.Initialize(root, ref args, ref settings, host, app, message: OnProcessMessage,
                    afterShutdown: startup.Dispose);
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

        internal async Task<int> CreateOffScreenBrowserAsync(string url)
        {
            await UiReady.ConfigureAwait(false);
            int browserId = 0;
            await session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, () =>
            {
                var window = new cef_window_info_t { windowless_rendering_enabled = 1 };
                var settings = new cef_browser_settings_t { background_color = 0xffffffff };
                browserId = session.CreateBrowser(ref window, ref settings, url);
            }).ConfigureAwait(false);
            return browserId;
        }

        internal Task StopAsync(TimeSpan timeout) => session.StopAsync(timeout);
    }
}
