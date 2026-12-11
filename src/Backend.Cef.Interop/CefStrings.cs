using System;

namespace Backend.Cef.Interop
{
    internal static unsafe class CefStrings
    {
        // The caller keeps the UTF-16 buffer pinned until the native call returns.
        internal static cef_string_utf16_t Borrow(char* buffer, int length) =>
            new cef_string_utf16_t { str = (nint)buffer, length = checked((nuint)length) };

        internal static string Read(cef_string_utf16_t* value) =>
            value == null || value->length == 0 ? string.Empty :
                new string((char*)value->str, 0, checked((int)value->length));

        // Output storage belongs to the caller. CEF releases its backing buffer.
        internal static string TakeOutput(cef_string_utf16_t* value)
        {
            try
            {
                return Read(value);
            }
            finally
            {
                NativeMethods.cef_string_utf16_clear((nint)value);
            }
        }

        // Userfree results transfer both the CEF structure and its buffer.
        internal static string? TakeUserFree(nint value)
        {
            if (value == 0)
            {
                return null;
            }
            try
            {
                return Read((cef_string_utf16_t*)value);
            }
            finally
            {
                NativeMethods.cef_string_userfree_utf16_free(value);
            }
        }

        internal static void CopyTo(string value, cef_string_utf16_t* output)
        {
            fixed (char* input = value)
            {
                if (NativeMethods.cef_string_utf16_set((nint)input, (nuint)value.Length, (nint)output, 1) == 0)
                {
                    throw new InvalidOperationException("CEF could not copy the UTF-16 string.");
                }
            }
        }
    }
}
