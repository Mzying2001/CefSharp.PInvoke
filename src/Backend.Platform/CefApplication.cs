using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Renderer;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Platform
{
    internal static unsafe class CefApplication
    {
        private sealed class ProcessHandlers(CefReference handler, IReadOnlyList<(string Name, string? Value)>? switches) : IDisposable
        {
            internal CefReference Handler { get; } = handler;
            internal IReadOnlyList<(string Name, string? Value)>? Switches { get; } = switches;
            public void Dispose() => Handler.Dispose();
        }

        private sealed record BrowserCallbacks(TaskCompletionSource<ulong> Ready, Action<long>? Schedule);

        internal static CefReference CreateForBrowser(TaskCompletionSource<ulong> ready, IReadOnlyList<(string Name, string? Value)>? switches,
            Action<long>? schedule)
        {
            nint handler = CefCallbackObject.Create<cef_browser_process_handler_t>(new BrowserCallbacks(ready, schedule));
            ((cef_browser_process_handler_t*)handler)->on_context_initialized =
#if CEF_WINDOWS
                (nint)(delegate* unmanaged[Stdcall]<nint, void>)&OnContextInitialized;
#else
                (nint)(delegate* unmanaged[Cdecl]<nint, void>)&OnContextInitialized;
#endif
            if (schedule != null)
            {
                ((cef_browser_process_handler_t*)handler)->on_schedule_message_pump_work =
#if CEF_WINDOWS
                    (nint)(delegate* unmanaged[Stdcall]<nint, long, void>)&OnScheduleMessagePumpWork;
#else
                    (nint)(delegate* unmanaged[Cdecl]<nint, long, void>)&OnScheduleMessagePumpWork;
#endif
            }
            return Create(CefReference.Take(handler), renderer: false, switches);
        }

        internal static CefReference CreateForRenderer() => Create(CefRenderer.CreateHandler(), renderer: true);

        private static CefReference Create(CefReference handler, bool renderer,
            IReadOnlyList<(string Name, string? Value)>? switches = null)
        {
            try
            {
                // The current host uses only built-in schemes in both processes.
                nint application = CefCallbackObject.Create<cef_app_t>(new ProcessHandlers(handler, switches));
                var app = (cef_app_t*)application;
#if CEF_WINDOWS
                nint getHandler = (nint)(delegate* unmanaged[Stdcall]<nint, nint>)&GetHandler;
#else
                nint getHandler = (nint)(delegate* unmanaged[Cdecl]<nint, nint>)&GetHandler;
#endif
                if (renderer)
                {
                    app->get_render_process_handler = getHandler;
                }
                else
                {
                    app->get_browser_process_handler = getHandler;
                    if (switches != null)
                    {
#if CEF_WINDOWS
                        app->on_before_command_line_processing = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, void>)&BeforeCommandLine;
#else
                        app->on_before_command_line_processing = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&BeforeCommandLine;
#endif
                    }
                }
                return CefReference.Take(application);
            }
            catch
            {
                handler.Dispose();
                throw;
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetHandler(nint self) => CefCallbackObject.Invoke<ProcessHandlers, nint>(self, "get_process_handler", 0,
            handlers => handlers.Handler.Use(pointer =>
            {
                CefReference.AddRef(pointer);
                return pointer;
            }), 0);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void BeforeCommandLine(nint self, nint processType, nint commandLine)
        {
            try
            {
                CefCallbackObject.Invoke<ProcessHandlers, int>(self, "on_before_command_line_processing", 0, handlers =>
                {
                    if (CefStrings.Read((cef_string_utf16_t*)processType).Length != 0)
                    {
                        return 0;
                    }
                    var command = (cef_command_line_t*)commandLine;
                    foreach (var (name, value) in handlers.Switches!)
                    {
                        fixed (char* nameText = name, valueText = value)
                        {
                            var key = CefStrings.Borrow(nameText, name.Length);
                            if (value == null)
                            {
                                command->append_switch_fn(commandLine, (nint)(&key));
                            }
                            else
                            {
                                var text = CefStrings.Borrow(valueText, value.Length);
                                command->append_switch_with_value_fn(commandLine, (nint)(&key), (nint)(&text));
                            }
                        }
                    }
                    return 0;
                }, 0);
            }
            finally
            {
                CefReference.Release(commandLine);
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnContextInitialized(nint self) => CefCallbackObject.Invoke<BrowserCallbacks, bool>(
            self, "on_context_initialized", 0, callbacks =>
            {
                CefThreads.Require(cef_thread_id_t.TID_UI);
                return callbacks.Ready.TrySetResult(CefThreads.ThreadId);
            }, false);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static void OnScheduleMessagePumpWork(nint self, long delay) => CefCallbackObject.Invoke<BrowserCallbacks, int>(
            self, "on_schedule_message_pump_work", 0, callbacks =>
            {
                callbacks.Schedule!(delay);
                return 0;
            }, 0);
    }
}
