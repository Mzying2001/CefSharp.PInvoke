using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal sealed class WindowsBrowserSession
    {
        private readonly CefSession session;
        private long nextRequest;

        private WindowsBrowserSession(CefSession session, Task<ulong> ready)
        {
            this.session = session;
            Ready = ready;
        }

        internal Task<ulong> Ready { get; }

        internal static unsafe WindowsBrowserSession Initialize(string root, ref cef_settings_t settings, Action<Action> dispatch,
            IReadOnlyDictionary<string, string?> switches)
        {
            CefLibrary.Load(root);
            using var startup = new CefMainArgs();
            var args = startup.Arguments;
            var ready = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var app = CefApplication.CreateForBrowser(ready, switches, null);
            var host = new CefHostCallbacks(dispatch, () => Array.Empty<int>(), 0, 0, null);
            var session = CefSession.Initialize(root, ref args, ref settings, host, app);
            return new WindowsBrowserSession(session, ready.Task);
        }

        internal async Task CreateAsync(cef_window_info_t window, cef_browser_settings_t settings, string url,
            string windowName, CefBrowserCallbacks callbacks, Action<int, int> rendererReady)
        {
            await Ready.ConfigureAwait(false);
            await Post(() => Create(window, settings, url, windowName, callbacks, rendererReady)).ConfigureAwait(false);
        }

        private unsafe void Create(cef_window_info_t window, cef_browser_settings_t settings, string url, string windowName,
            CefBrowserCallbacks callbacks, Action<int, int> rendererReady)
        {
            try
            {
                if (!string.IsNullOrEmpty(windowName))
                {
                    CefStrings.CopyTo(windowName, &window.window_name);
                }
                session.CreateBrowser(ref window, ref settings, url, callbacks, (browser, frame, source, message) =>
                {
                    if (source != cef_process_id_t.PID_RENDERER || ((cef_frame_t*)frame)->is_main_fn(frame) == 0 ||
                        !RendererReadyMessage.TryRead(message, out int pid))
                    {
                        return false;
                    }
                    rendererReady(CefBrowser.Identifier(browser), pid);
                    return true;
                });
            }
            finally
            {
                NativeMethods.cef_string_utf16_clear((nint)(&window.window_name));
            }
        }

        internal CefBrowser GetBrowser(int id) => session.GetBrowser(id);
        internal Task CloseAsync(int id) => session.CloseBrowserAsync(id);
        internal Task StopAsync(TimeSpan timeout) => session.StopAsync(timeout);

        internal Task Post(Action action) => session.Post(Interlocked.Increment(ref nextRequest), cef_thread_id_t.TID_UI, action);
    }
}
