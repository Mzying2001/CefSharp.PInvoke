using Backend.Cef;
using Backend.Cef.Interop;
#if NET8_0_OR_GREATER
using Backend.Renderer;
#endif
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
        private sealed class ProcessHandlers(CefReference handler, IReadOnlyDictionary<string, string?>? switches) : IDisposable
        {
            internal CefReference Handler { get; } = handler;
            internal IReadOnlyDictionary<string, string?>? Switches { get; } = switches;
            public void Dispose() => Handler.Dispose();
        }

        private sealed class BrowserCallbacks(TaskCompletionSource<ulong> ready, Action<long>? schedule)
        {
            internal TaskCompletionSource<ulong> Ready { get; } = ready;
            internal Action<long>? Schedule { get; } = schedule;
        }

        internal static CefReference CreateForBrowser(TaskCompletionSource<ulong> ready, IReadOnlyDictionary<string, string?>? switches,
            Action<long>? schedule)
        {
            nint handler = CefCallbackObject.Create<cef_browser_process_handler_t>(new BrowserCallbacks(ready, schedule));
            ((cef_browser_process_handler_t*)handler)->on_context_initialized =
#if !NET8_0_OR_GREATER
                Marshal.GetFunctionPointerForDelegate(ContextInitializedCallback);
#elif CEF_WINDOWS
                (nint)(delegate* unmanaged[Stdcall]<nint, void>)&OnContextInitialized;
#else
                (nint)(delegate* unmanaged[Cdecl]<nint, void>)&OnContextInitialized;
#endif
            if (schedule != null)
            {
                ((cef_browser_process_handler_t*)handler)->on_schedule_message_pump_work =
#if !NET8_0_OR_GREATER
                    Marshal.GetFunctionPointerForDelegate(ScheduleMessagePumpCallback);
#elif CEF_WINDOWS
                    (nint)(delegate* unmanaged[Stdcall]<nint, long, void>)&OnScheduleMessagePumpWork;
#else
                    (nint)(delegate* unmanaged[Cdecl]<nint, long, void>)&OnScheduleMessagePumpWork;
#endif
            }
            return Create(CefReference.Take(handler), renderer: false, switches);
        }

#if NET8_0_OR_GREATER
        internal static CefReference CreateForRenderer() => Create(CefRenderer.CreateHandler(), renderer: true);
#endif

        private static CefReference Create(CefReference handler, bool renderer,
            IReadOnlyDictionary<string, string?>? switches = null)
        {
            try
            {
                // The current host uses only built-in schemes in both processes.
                nint application = CefCallbackObject.Create<cef_app_t>(new ProcessHandlers(handler, switches));
                var app = (cef_app_t*)application;
#if !NET8_0_OR_GREATER
                nint getHandler = Marshal.GetFunctionPointerForDelegate(GetHandlerCallback);
#elif CEF_WINDOWS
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
#if !NET8_0_OR_GREATER
                        app->on_before_command_line_processing = Marshal.GetFunctionPointerForDelegate(CommandLineCallback);
#elif CEF_WINDOWS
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

#if !NET8_0_OR_GREATER
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate nint HandlerGetter(nint self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CommandLineHandler(nint self, nint processType, nint commandLine);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ContextInitializedHandler(nint self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void ScheduleMessagePumpHandler(nint self, long delay);

        private static readonly HandlerGetter GetHandlerCallback = GetHandler;
        private static readonly CommandLineHandler CommandLineCallback = BeforeCommandLine;
        private static readonly ContextInitializedHandler ContextInitializedCallback = OnContextInitialized;
        private static readonly ScheduleMessagePumpHandler ScheduleMessagePumpCallback = OnScheduleMessagePumpWork;
#else
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
#endif
        private static nint GetHandler(nint self) => CefCallbackObject.Invoke<ProcessHandlers, nint>(self, "get_process_handler", 0,
            handlers => handlers.Handler.Use(pointer =>
            {
                CefReference.AddRef(pointer);
                return pointer;
            }), 0);

#if NET8_0_OR_GREATER
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
#endif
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
                    foreach (var argument in handlers.Switches!)
                    {
                        string name = argument.Key;
                        string? value = argument.Value;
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

#if NET8_0_OR_GREATER
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
#endif
        private static void OnContextInitialized(nint self) => CefCallbackObject.Invoke<BrowserCallbacks, bool>(
            self, "on_context_initialized", 0, callbacks =>
            {
                CefThreads.Require(cef_thread_id_t.TID_UI);
                return callbacks.Ready.TrySetResult(CefThreads.ThreadId);
            }, false);

#if NET8_0_OR_GREATER
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
#endif
        private static void OnScheduleMessagePumpWork(nint self, long delay) => CefCallbackObject.Invoke<BrowserCallbacks, int>(
            self, "on_schedule_message_pump_work", 0, callbacks =>
            {
                callbacks.Schedule!(delay);
                return 0;
            }, 0);
    }
}
