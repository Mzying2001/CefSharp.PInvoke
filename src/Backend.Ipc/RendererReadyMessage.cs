using Backend.Cef;
using Backend.Cef.Interop;
using System;

namespace Backend.Ipc
{
    internal static unsafe class RendererReadyMessage
    {
        private const string Name = "Backend.Renderer.Ready";
        internal const int Version = 1;

        internal static CefReference Create(int version, int processId)
        {
            CefReference message;
            fixed (char* buffer = Name)
            {
                var name = CefStrings.Borrow(buffer, Name.Length);
                message = CefReference.Take(NativeMethods.cef_process_message_create((nint)(&name)));
            }

            try
            {
                message.Use(pointer =>
                {
                    using var arguments = GetArguments(pointer);
                    return arguments.Use(list =>
                    {
                        var values = (cef_list_value_t*)list;
                        if (values->set_size_fn(list, 2) == 0 || values->set_int_fn(list, 0, version) == 0 ||
                            values->set_int_fn(list, 1, processId) == 0)
                        {
                            throw new InvalidOperationException("CEF could not write the renderer handshake.");
                        }
                        return 0;
                    });
                });
                return message;
            }
            catch
            {
                message.Dispose();
                throw;
            }
        }

        internal static bool TryRead(nint message, out int processId)
        {
            processId = 0;
            if (CefStrings.TakeUserFree(((cef_process_message_t*)message)->get_name_fn(message)) != Name)
            {
                return false;
            }

            using var arguments = GetArguments(message);
            processId = arguments.Use(list =>
            {
                var values = (cef_list_value_t*)list;
                if (values->get_size_fn(list) != 2 || values->get_type_fn(list, 0) != cef_value_type_t.VTYPE_INT ||
                    values->get_type_fn(list, 1) != cef_value_type_t.VTYPE_INT)
                {
                    throw new InvalidOperationException("Invalid CEF renderer handshake arguments.");
                }
                int actualVersion = values->get_int_fn(list, 0);
                if (actualVersion != Version)
                {
                    throw new InvalidOperationException($"Renderer protocol version mismatch. Expected {Version}, got {actualVersion}.");
                }
                int pid = values->get_int_fn(list, 1);
                return pid > 0 ? pid : throw new InvalidOperationException("Invalid PID in the CEF renderer handshake.");
            });
            return true;
        }

        private static CefReference GetArguments(nint message)
        {
            nint list = ((cef_process_message_t*)message)->get_argument_list_fn(message);
            return list != 0 ? CefReference.Take(list) :
                throw new InvalidOperationException("The CEF renderer handshake has no argument list.");
        }
    }
}
