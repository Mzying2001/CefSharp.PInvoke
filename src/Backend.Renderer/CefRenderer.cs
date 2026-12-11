using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Ipc;
using System;
using System.Runtime.InteropServices;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Renderer
{
    internal static unsafe class CefRenderer
    {
        private static readonly object HandlerState = new object();

        internal static CefReference CreateHandler()
        {
            nint handler = CefCallbackObject.Create<cef_render_process_handler_t>(HandlerState);
#if CEF_WINDOWS
            ((cef_render_process_handler_t*)handler)->on_context_created =
                (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)&OnContextCreated;
#else
            ((cef_render_process_handler_t*)handler)->on_context_created =
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&OnContextCreated;
#endif
            return CefReference.Take(handler);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnContextCreated(nint self, nint browser, nint frame, nint context)
        {
            try
            {
                CefCallbackObject.Invoke<object, int>(self, "on_context_created", browser, _ =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                    var mainFrame = (cef_frame_t*)frame;
                    if (mainFrame->is_main_fn(frame) != 0)
                    {
                        var frameId = RendererReadyMessage.FrameIdentifier(frame) ??
                            throw new InvalidOperationException("The CEF renderer frame has no identifier.");
                        using var message = RendererReadyMessage.Create(RendererReadyMessage.Version, Environment.ProcessId,
                            CefBrowser.Identifier(browser), frameId);
                        message.Use(pointer =>
                        {
                            CefReference.AddRef(pointer);
                            mainFrame->send_process_message_fn(frame, cef_process_id_t.PID_BROWSER, pointer);
                            return 0;
                        });
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(context);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }
    }
}
