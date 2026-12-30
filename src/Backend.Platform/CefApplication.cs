using Backend.Cef;
using Backend.Cef.Interop;
using Backend.Renderer;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
            IReadOnlyDictionary<string, cef_scheme_options_t>? schemes, Action<nint>? register, Func<string, string, string>? mergeFeatures) : IDisposable
        {
            internal CefReference? Handler { get; } = handler;
            internal Func<string, string, string>? MergeFeatures { get; } = mergeFeatures;
            internal Action<nint>? Register { get; } = register;
            internal IReadOnlyDictionary<string, string?>? Switches { get; } = switches;
            internal IReadOnlyDictionary<string, cef_scheme_options_t>? Schemes { get; } = schemes;
            public void Dispose() => Handler?.Dispose();
        }

        private sealed class BrowserCallbacks(TaskCompletionSource<ulong> ready, Action<long>? schedule,
            IReadOnlyDictionary<string, cef_scheme_options_t>? schemes, Func<IReadOnlyDictionary<string, string>, string, bool>? relaunch)
        {
            internal TaskCompletionSource<ulong> Ready { get; } = ready;
            internal Action<long>? Schedule { get; } = schedule;
            internal Func<IReadOnlyDictionary<string, string>, string, bool>? Relaunch { get; } = relaunch;
            internal IReadOnlyDictionary<string, cef_scheme_options_t>? Schemes { get; } = schemes;
        }

        internal static CefReference CreateForBrowser(TaskCompletionSource<ulong> ready, IReadOnlyDictionary<string, string?>? switches,
            Action<long>? schedule, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes = null,
            Func<IReadOnlyDictionary<string, string>, string, bool>? relaunch = null,
            Action<nint, Dictionary<string, cef_scheme_options_t>>? register = null, Func<string, string, string>? mergeFeatures = null)
        {
            var registered = CefCustomSchemes.Snapshot(schemes);
            if (register != null) { registered ??= new(StringComparer.Ordinal); }
            nint handler = CefCallbackObject.Create<cef_browser_process_handler_t>(new BrowserCallbacks(ready, schedule, registered, relaunch));
            if (relaunch != null)
            {
                ((cef_browser_process_handler_t*)handler)->on_already_running_app_relaunch =
                    Marshal.GetFunctionPointerForDelegate(RelaunchCallback);
            }
            if (registered != null)
            {
                ((cef_browser_process_handler_t*)handler)->on_before_child_process_launch =
                    Marshal.GetFunctionPointerForDelegate(ChildLaunchCallback);
            }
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
            return Create(CefReference.Take(handler), renderer: false, switches, registered,
                register == null ? null : registrar => register(registrar, registered!), mergeFeatures);
        }

        internal static CefReference CreateForChild(bool renderer, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes,
            Action? initialized, Action<nint, nint, nint, bool>? contextChanged)
        {
            var registered = CefCustomSchemes.Snapshot(schemes);
            return Create(renderer ? CefRenderer.CreateHandler(initialized, contextChanged) : null, renderer, null, registered);
        }

        private static CefReference Create(CefReference? handler, bool renderer,
            IReadOnlyDictionary<string, string?>? switches, IReadOnlyDictionary<string, cef_scheme_options_t>? schemes, Action<nint>? register = null, Func<string, string, string>? mergeFeatures = null)
        {
            try
            {
                nint application = CefCallbackObject.Create<cef_app_t>(new ProcessHandlers(handler, switches, schemes, register, mergeFeatures));
                var app = (cef_app_t*)application;
                if (schemes != null)
                {
                    app->on_register_custom_schemes = Marshal.GetFunctionPointerForDelegate(RegisterSchemesCallback);
                }
#if CEF_WINDOWS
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
                handler?.Dispose();
                throw;
            }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static nint GetHandler(nint self) => CefCallbackObject.Invoke<ProcessHandlers, nint>(self, "get_process_handler", 0,
            handlers => handlers.Handler!.Use(pointer =>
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
                    foreach (var argument in handlers.Switches!)
                    {
                        string name = argument.Key;
                        string? value = argument.Value;
                        fixed (char* nameText = name)
                        {
                            var key = CefStrings.Borrow(nameText, name.Length);
                            // CEF supplies its own feature list before this callback. Replacing it can break Chrome windows.
                            bool features = name is "enable-features" or "disable-features";
                            if (features)
                            {
                                if (handlers.MergeFeatures != null)
                                {
                                    string? existing = CefStrings.TakeUserFree(command->get_switch_value_fn(commandLine, (nint)(&key)));
                                    if (!string.IsNullOrEmpty(existing))
                                        value = handlers.MergeFeatures(existing, value ?? string.Empty);
                                }
                                command->remove_switch_fn(commandLine, (nint)(&key));
                            }
                            else if (command->has_switch_fn(commandLine, (nint)(&key)) != 0) { continue; }

                            if (string.IsNullOrEmpty(value))
                            {
                                command->append_switch_fn(commandLine, (nint)(&key));
                            }
                            else fixed (char* valueText = value)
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

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int RelaunchHandler(nint self, nint commandLine, nint currentDirectory);

        private static readonly RelaunchHandler RelaunchCallback = (self, commandLine, currentDirectory) =>
        {
            try
            {
                return CefCallbackObject.Invoke<BrowserCallbacks, int>(self, "on_already_running_app_relaunch", 0, callbacks =>
                {
                    CefThreads.Require(cef_thread_id_t.TID_UI);
                    var args = ReadCommandLine(commandLine);
                    return callbacks.Relaunch!(args, CefStrings.Read((cef_string_utf16_t*)currentDirectory)) ? 1 : 0;
                }, 0);
            }
            finally { CefReference.Release(commandLine); }
        };

        private static IReadOnlyDictionary<string, string> ReadCommandLine(nint commandLine)
        {
            var command = (cef_command_line_t*)commandLine;
            var args = new Dictionary<string, string>();
            nint arguments = NativeMethods.cef_string_list_alloc();
            nint switches = NativeMethods.cef_string_map_alloc();
            try
            {
                if (arguments == 0 || switches == 0) { throw new OutOfMemoryException(); }
                command->get_arguments_fn(commandLine, arguments);
                command->get_switches_fn(commandLine, switches);
                for (nuint i = 0, count = NativeMethods.cef_string_list_size(arguments); i < count; i++)
                {
                    cef_string_utf16_t argument = default;
                    NativeMethods.cef_string_list_value(arguments, i, (nint)(&argument));
                    args[CefStrings.TakeOutput(&argument)] = string.Empty;
                }
                for (nuint i = 0, count = NativeMethods.cef_string_map_size(switches); i < count; i++)
                {
                    cef_string_utf16_t key = default, value = default;
                    NativeMethods.cef_string_map_key(switches, i, (nint)(&key));
                    string name = CefStrings.TakeOutput(&key);
                    NativeMethods.cef_string_map_value(switches, i, (nint)(&value));
                    args[name] = CefStrings.TakeOutput(&value);
                }
                return new ReadOnlyDictionary<string, string>(args);
            }
            finally
            {
                if (arguments != 0) { NativeMethods.cef_string_list_free(arguments); }
                if (switches != 0) { NativeMethods.cef_string_map_free(switches); }
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void SchemeCallback(nint self, nint value);

        private static readonly SchemeCallback RegisterSchemesCallback = (self, registrar) =>
            CefCallbackObject.Invoke<ProcessHandlers, int>(self, "on_register_custom_schemes", 0, handlers =>
            {
                CefCustomSchemes.Register(registrar, handlers.Schemes!);
                handlers.Register?.Invoke(registrar);
                return 0;
            }, 0);

        private static readonly SchemeCallback ChildLaunchCallback = (self, command) =>
        {
            try
            {
                CefCallbackObject.Invoke<BrowserCallbacks, int>(self, "on_before_child_process_launch", 0, callbacks =>
                {
                    if (callbacks.Schemes is { Count: > 0 } schemes)
                    {
                        CefCustomSchemes.AppendToChild(command, schemes);
                    }
                    return 0;
                }, 0);
            }
            finally { CefReference.Release(command); }
        };
    }
}
