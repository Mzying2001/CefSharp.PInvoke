using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Runtime.InteropServices;
#if CEF_WINDOWS
using CefCallConv = System.Runtime.CompilerServices.CallConvStdcall;
#else
using CefCallConv = System.Runtime.CompilerServices.CallConvCdecl;
#endif

namespace Backend.Renderer
{
    internal static unsafe class V8Function
    {
        internal delegate nint Handler(ReadOnlySpan<nint> arguments);

        internal static CefReference Create(string name, Handler execute)
        {
            using var handler = CefReference.Take(CefCallbackObject.Create<cef_v8_handler_t>(execute));
            return handler.Use(pointer =>
            {
#if CEF_WINDOWS
                ((cef_v8_handler_t*)pointer)->execute =
                    (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nuint, nint, nint, nint, int>)&Execute;
#else
                ((cef_v8_handler_t*)pointer)->execute =
                    (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nuint, nint, nint, nint, int>)&Execute;
#endif
                fixed (char* text = name)
                {
                    var native = CefStrings.Borrow(text, name.Length);
                    CefReference.AddRef(pointer);
                    return CefReference.Take(NativeMethods.cef_v8_value_create_function((nint)(&native), pointer));
                }
            });
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CefCallConv) })]
        private static int Execute(nint self, nint name, nint receiver, nuint count, nint arguments, nint result, nint exception)
        {
            try
            {
                return CefCallbackObject.Invoke<Handler, int>(self, "cef_v8_handler.execute", 0, execute =>
                {
                    try
                    {
                        CefThreads.Require(cef_thread_id_t.TID_RENDERER);
                        *(nint*)result = execute(new ReadOnlySpan<nint>((void*)arguments, checked((int)count)));
                    }
                    catch (Exception error)
                    {
                        CefStrings.CopyTo(error.Message, (cef_string_utf16_t*)exception);
                    }
                    return 1;
                }, 0);
            }
            finally
            {
                for (nuint i = 0; i < count; i++)
                {
                    CefReference.Release(((nint*)arguments)[i]);
                }
                if (receiver != 0) { CefReference.Release(receiver); }
            }
        }

        internal static CefReference Get(nint value, string key)
        {
            fixed (char* text = key)
            {
                var native = CefStrings.Borrow(text, key.Length);
                return CefReference.Take(((cef_v8_value_t*)value)->get_value_bykey_fn(value, (nint)(&native)));
            }
        }

        internal static void Set(nint value, string key, CefReference item, bool readOnly = false)
        {
            item.Use(pointer =>
            {
                fixed (char* text = key)
                {
                    var native = CefStrings.Borrow(text, key.Length);
                    CefReference.AddRef(pointer);
                    var attributes = readOnly ? cef_v8_propertyattribute_t.V8_PROPERTY_ATTRIBUTE_READONLY :
                        cef_v8_propertyattribute_t.V8_PROPERTY_ATTRIBUTE_NONE;
                    if (((cef_v8_value_t*)value)->set_value_bykey_fn(value, (nint)(&native), pointer, attributes) == 0)
                    {
                        throw new InvalidOperationException($"CEF could not set JavaScript property '{key}'.");
                    }
                }
                return 0;
            });
        }

        internal static CefReference Call(nint function, nint receiver, ReadOnlySpan<nint> arguments)
        {
            if (receiver != 0) { CefReference.AddRef(receiver); }
            foreach (nint argument in arguments) { CefReference.AddRef(argument); }
            fixed (nint* values = arguments)
            {
                var native = (cef_v8_value_t*)function;
                nint result = native->execute_function_fn(function, receiver, (nuint)arguments.Length, (nint)values);
                if (result != 0) { return CefReference.Take(result); }
                nint exception = native->get_exception_fn(function);
                using var failure = exception == 0 ? null : CefReference.Take(exception);
                if (exception != 0) { native->clear_exception_fn(function); }
                throw new InvalidOperationException(CefRenderer.DescribeException(exception));
            }
        }

        internal static string ReadString(nint value) =>
            CefStrings.TakeUserFree(((cef_v8_value_t*)value)->get_string_value_fn(value)) ?? string.Empty;
    }
}
