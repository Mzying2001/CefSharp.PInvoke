using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Renderer;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Backend.Platform
{
    internal static unsafe class CefApplication
    {
        internal static CefReference CreateForBrowser(TaskCompletionSource<ulong> ready)
        {
            nint handler = CefCallbackObject.Create<cef_browser_process_handler_t>(ready);
            ((cef_browser_process_handler_t*)handler)->on_context_initialized =
                (nint)(delegate* unmanaged[Stdcall]<nint, void>)&OnContextInitialized;
            return Create(CefReference.Take(handler), renderer: false);
        }

        internal static CefReference CreateForRenderer() => Create(CefRenderer.CreateHandler(), renderer: true);

        private static CefReference Create(CefReference handler, bool renderer)
        {
            try
            {
                // The current host uses only built-in schemes in both processes.
                nint application = CefCallbackObject.Create<cef_app_t>(handler);
                var app = (cef_app_t*)application;
                nint getHandler = (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetHandler;
                if (renderer)
                {
                    app->get_render_process_handler = getHandler;
                }
                else
                {
                    app->get_browser_process_handler = getHandler;
                }
                return CefReference.Take(application);
            }
            catch
            {
                handler.Dispose();
                throw;
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static nint GetHandler(nint self) => CefCallbackObject.Invoke<CefReference, nint>(self, "get_process_handler", 0,
            handler => handler.Use(pointer =>
            {
                CefReference.AddRef(pointer);
                return pointer;
            }), 0);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static void OnContextInitialized(nint self) => CefCallbackObject.Invoke<TaskCompletionSource<ulong>, bool>(
            self, "on_context_initialized", 0, ready =>
            {
                CefThreads.Require(cef_thread_id_t.TID_UI);
                return ready.TrySetResult(CefThreads.ThreadId);
            }, false);
    }
}
