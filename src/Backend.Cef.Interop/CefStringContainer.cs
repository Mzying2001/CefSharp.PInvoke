using System;

namespace Backend.Cef.Interop
{
    internal enum CefStringContainerKind
    {
        List,
        Map,
        MultiMap,
    }

    internal sealed unsafe class CefStringContainer : IDisposable
    {
        private readonly object gate = new object();
        private readonly CefStringContainerKind kind;
        private nint handle;

        internal CefStringContainer(CefStringContainerKind kind)
        {
            this.kind = kind;
            handle = kind switch
            {
                CefStringContainerKind.List => NativeMethods.cef_string_list_alloc(),
                CefStringContainerKind.Map => NativeMethods.cef_string_map_alloc(),
                CefStringContainerKind.MultiMap => NativeMethods.cef_string_multimap_alloc(),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            };
            if (handle == 0)
            {
                throw new InvalidOperationException($"CEF could not allocate the string {kind}.");
            }
        }

        internal nint Handle => handle != 0 ? handle : throw new ObjectDisposedException(nameof(CefStringContainer));

        internal int Count
        {
            get
            {
                lock (gate)
                {
                    return checked((int)(kind switch
                    {
                        CefStringContainerKind.List => NativeMethods.cef_string_list_size(Handle),
                        CefStringContainerKind.Map => NativeMethods.cef_string_map_size(Handle),
                        _ => NativeMethods.cef_string_multimap_size(Handle),
                    }));
                }
            }
        }

        internal void Append(string value, string? key = null)
        {
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value));
            }
            if (kind != CefStringContainerKind.List && key == null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            lock (gate)
            {
                fixed (char* chars = value, keyChars = key)
                {
                    var input = CefStrings.Borrow(chars, value.Length);
                    if (kind == CefStringContainerKind.List)
                    {
                        NativeMethods.cef_string_list_append(Handle, (nint)(&input));
                        return;
                    }

                    var nativeKey = CefStrings.Borrow(keyChars, key!.Length);
                    int result = kind == CefStringContainerKind.Map
                        ? NativeMethods.cef_string_map_append(Handle, (nint)(&nativeKey), (nint)(&input))
                        : NativeMethods.cef_string_multimap_append(Handle, (nint)(&nativeKey), (nint)(&input));
                    if (result == 0)
                    {
                        throw new InvalidOperationException($"CEF could not append to the string {kind}.");
                    }
                }
            }
        }

        internal void ReadKeys(nint dictionary)
        {
            lock (gate)
            {
                if (kind != CefStringContainerKind.List ||
                    ((cef_dictionary_value_t*)dictionary)->get_keys_fn(dictionary, Handle) == 0)
                {
                    throw new InvalidOperationException("CEF dictionary key enumeration failed.");
                }
            }
        }

        internal string GetValue(int index)
        {
            if (index < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            lock (gate)
            {
                cef_string_utf16_t output = default;
                int result = kind switch
                {
                    CefStringContainerKind.List => NativeMethods.cef_string_list_value(Handle, (nuint)index, (nint)(&output)),
                    CefStringContainerKind.Map => NativeMethods.cef_string_map_value(Handle, (nuint)index, (nint)(&output)),
                    _ => NativeMethods.cef_string_multimap_value(Handle, (nuint)index, (nint)(&output)),
                };
                string value = CefStrings.TakeOutput(&output);
                return result != 0 ? value : throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (handle == 0)
                {
                    return;
                }
                switch (kind)
                {
                    case CefStringContainerKind.List:
                        NativeMethods.cef_string_list_free(handle);
                        break;
                    case CefStringContainerKind.Map:
                        NativeMethods.cef_string_map_free(handle);
                        break;
                    case CefStringContainerKind.MultiMap:
                        NativeMethods.cef_string_multimap_free(handle);
                        break;
                }
                handle = 0;
            }
        }
    }
}
