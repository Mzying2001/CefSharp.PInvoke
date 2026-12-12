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
        private sealed class ProcessHandlers(CefReference? handler, IReadOnlyDictionary<string, string?>? switches,
            IReadOnlyDictionary<string, cef_scheme_options_t>? schemes) : IDisposable
        {
            internal CefReference? Handler { get; } = handler;
            internal IReadOnlyDictionary<string, string?>? Switches { get; } = switches;
            internal IReadOnlyDictionary<string, cef_scheme_options_t>? Schemes { get; } = schemes;
            public void Dispose() => Handler?.Dispose();
        }

        private sealed class BrowserCallbacks(TaskCompletionSource<ulong> ready, Action<long>? schedule,
            IReadOnlyDictionary<string, cef_scheme_options_t>? schemes)
        {
            internal TaskCompletionSource<ulong> Ready { get; } = ready;
            internal Action<long>? Schedule { get; } = schedule;
            internal IReadOnlyDictionary<string, cef_scheme_options_t>? Schemes { get; } = schemes;
        }

        internal static CefReference CreateForBrowser(TaskCompletionSource<ulong> ready, IReadOnlyDictionary<string, string?>? switches,
            Action<long>? schedule, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes = null)
        {
            var registered = CefCustomSchemes.Snapshot(schemes);
            nint handler = CefCallbackObject.Create<cef_browser_process_handler_t>(new BrowserCallbacks(ready, schedule, registered));
            if (registered != null)
            {
                ((cef_browser_process_handler_t*)handler)->on_before_child_process_launch =
                    Marshal.GetFunctionPointerForDelegate(ChildLaunchCallback);
            }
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
            return Create(CefReference.Take(handler), renderer: false, switches, registered);
        }

#if NET8_0_OR_GREATER
        internal static CefReference CreateForChild(bool renderer, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes)
        {
            var registered = CefCustomSchemes.Snapshot(schemes);
            return Create(renderer ? CefRenderer.CreateHandler() : null, renderer, null, registered);
        }
#endif

        private static CefReference Create(CefReference? handler, bool renderer,
            IReadOnlyDictionary<string, string?>? switches, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes)
        {
            try
            {
                nint application = CefCallbackObject.Create<cef_app_t>(new ProcessHandlers(handler, switches, schemes));
                var app = (cef_app_t*)application;
                if (schemes != null)
                {
                    app->on_register_custom_schemes = Marshal.GetFunctionPointerForDelegate(RegisterSchemesCallback);
                }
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
                else if (handler != null)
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
                handler?.Dispose();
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
            handlers => handlers.Handler!.Use(pointer =>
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
#if CEF_MAC
                        if (name == "disable-features")
                        {
                            fixed (char* existingName = name)
                            {
                                var key = CefStrings.Borrow(existingName, name.Length);
                                var current = CefStrings.TakeUserFree(command->get_switch_value_fn(commandLine, (nint)(&key)));
                                if (!string.IsNullOrEmpty(current)) { value = current + "," + value; }
                            }
                        }
#endif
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

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void SchemeCallback(nint self, nint value);

        private static readonly SchemeCallback RegisterSchemesCallback = (self, registrar) =>
            CefCallbackObject.Invoke<ProcessHandlers, int>(self, "on_register_custom_schemes", 0, handlers =>
            {
                CefCustomSchemes.Register(registrar, handlers.Schemes!);
                return 0;
            }, 0);

        private static readonly SchemeCallback ChildLaunchCallback = (self, command) =>
        {
            try
            {
                CefCallbackObject.Invoke<BrowserCallbacks, int>(self, "on_before_child_process_launch", 0, callbacks =>
                {
                    CefCustomSchemes.AppendToChild(command, callbacks.Schemes!);
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(command); }
        };
    }
}
