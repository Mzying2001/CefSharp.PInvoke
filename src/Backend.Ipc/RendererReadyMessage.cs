using Backend.Cef;
using Backend.Cef.Interop;
using System;

namespace Backend.Ipc
{
    internal static unsafe class RendererReadyMessage
    {
        private const string Name = "Backend.Renderer.Ready";
        internal const int Version = 3;

        internal static CefReference Create(int version, int processId, int browserId, string frameId)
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
                        fixed (char* buffer = frameId)
                        {
                            var frame = CefStrings.Borrow(buffer, frameId.Length);
                            if (values->set_size_fn(list, 4) == 0 || values->set_int_fn(list, 0, version) == 0 ||
                                values->set_int_fn(list, 1, processId) == 0 || values->set_int_fn(list, 2, browserId) == 0 ||
                                values->set_string_fn(list, 3, (nint)(&frame)) == 0)
                            {
                                throw new InvalidOperationException("CEF could not write the renderer handshake.");
                            }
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

        internal static bool TryReadFromRenderer(nint browser, nint frame, cef_process_id_t source, nint message, out int processId)
        {
            processId = 0;
            if (source != cef_process_id_t.PID_RENDERER ||
                CefStrings.TakeUserFree(((cef_process_message_t*)message)->get_name_fn(message)) != Name)
            {
                return false;
            }

            using var arguments = GetArguments(message);
            processId = arguments.Use(list =>
            {
                var values = (cef_list_value_t*)list;
                if (values->get_size_fn(list) == 0 || values->get_type_fn(list, 0) != cef_value_type_t.VTYPE_INT)
                {
                    throw new InvalidOperationException("Invalid CEF renderer handshake arguments.");
                }
                int actualVersion = values->get_int_fn(list, 0);
                if (actualVersion != Version)
                {
                    throw new InvalidOperationException($"Renderer protocol version mismatch. Expected {Version}, got {actualVersion}.");
                }
                if (values->get_size_fn(list) != 4 || values->get_type_fn(list, 1) != cef_value_type_t.VTYPE_INT ||
                    values->get_type_fn(list, 2) != cef_value_type_t.VTYPE_INT ||
                    values->get_type_fn(list, 3) != cef_value_type_t.VTYPE_STRING)
                {
                    throw new InvalidOperationException("Invalid CEF renderer handshake arguments.");
                }
                string? frameId = CefStrings.TakeUserFree(values->get_string_fn(list, 3));
                int browserId = values->get_int_fn(list, 2);
                int pid = values->get_int_fn(list, 1);
                if (pid <= 0 || string.IsNullOrEmpty(frameId) || browser == 0 || frame == 0 ||
                    browserId != CefBrowser.Identifier(browser) || frameId != FrameIdentifier(frame) ||
                    ((cef_frame_t*)frame)->is_main_fn(frame) == 0)
                {
                    throw new InvalidOperationException("CEF renderer handshake does not match the originating browser and main frame.");
                }
                return pid;
            });
            return true;
        }

        internal static string? FrameIdentifier(nint frame) =>
            CefStrings.TakeUserFree(((cef_frame_t*)frame)->get_identifier_fn(frame));

        internal static CefReference GetArguments(nint message)
        {
            nint list = ((cef_process_message_t*)message)->get_argument_list_fn(message);
            return list != 0 ? CefReference.Take(list) :
                throw new InvalidOperationException("The CEF renderer handshake has no argument list.");
        }
    }
}
