using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BrowserLifecycle
{
    internal static unsafe class SchemeFixture
    {
        private const string Scheme = "pinvoke-test";
        private const string Domain = "fixture";
        internal const string Url = Scheme + "://" + Domain + "/index.html";
        internal static IReadOnlyDictionary<string, cef_scheme_options_t> Schemes { get; } = new Dictionary<string, cef_scheme_options_t>
        {
            [Scheme] = cef_scheme_options_t.CEF_SCHEME_OPTION_STANDARD | cef_scheme_options_t.CEF_SCHEME_OPTION_SECURE
        };

        private static readonly byte[] Page = """
            <!doctype html><meta charset="utf-8">
            <style>
              body { margin: 0; background: black }
              body.verified { background: #db3412 }
              body.verified div { position: fixed; inset: 0 0 0 50%; background: #2468bc }
            </style>
            <body><div></div>
            <script>
              if (isSecureContext && location.protocol === 'pinvoke-test:' && location.hostname === 'fixture') {
                document.body.className = 'verified';
              }
            </script>
            """u8.ToArray();

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint FactoryCallback(nint self, nint browser, nint frame, nint scheme, nint request);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int OpenCallback(nint self, nint request, nint handle, nint callback);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void HeadersCallback(nint self, nint response, nint length, nint redirect);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate int ReadCallback(nint self, nint buffer, int maximum, nint actual, nint callback);

        private static readonly FactoryCallback CreateHandler = Create;
        private static readonly OpenCallback OpenHandler = Open;
        private static readonly HeadersCallback HeadersHandler = Headers;
        private static readonly ReadCallback ReadHandler = Read;

        internal static void Register()
        {
            using var factory = CefReference.Take(CefCallbackObject.Create<cef_scheme_handler_factory_t>(new object()));
            factory.Use(pointer =>
            {
                ((cef_scheme_handler_factory_t*)pointer)->create = Marshal.GetFunctionPointerForDelegate(CreateHandler);
                CefReference.AddRef(pointer);
                SetFactory(pointer);
                return 0;
            });
        }

        internal static void Unregister() => SetFactory(0);

        private static void SetFactory(nint factory)
        {
            fixed (char* scheme = Scheme, domain = Domain)
            {
                var schemeName = CefStrings.Borrow(scheme, Scheme.Length);
                var domainName = CefStrings.Borrow(domain, Domain.Length);
                if (NativeMethods.cef_register_scheme_handler_factory((nint)(&schemeName), (nint)(&domainName), factory) == 0)
                {
                    throw new InvalidOperationException("CEF could not set the fixture scheme factory.");
                }
            }
        }

        private static nint Create(nint self, nint browser, nint frame, nint scheme, nint request)
        {
            try
            {
                return CefCallbackObject.Invoke<object, nint>(self, "create_scheme_resource", browser, _ =>
                {
                    var native = (cef_request_t*)request;
                    string? url = CefStrings.TakeUserFree(native->get_url_fn(request));
                    if (url != Url) { return 0; }
                    nint pointer = CefCallbackObject.Create<cef_resource_handler_t>(new Resource());
                    var resource = (cef_resource_handler_t*)pointer;
                    resource->open = Marshal.GetFunctionPointerForDelegate(OpenHandler);
                    resource->get_response_headers = Marshal.GetFunctionPointerForDelegate(HeadersHandler);
                    resource->read = Marshal.GetFunctionPointerForDelegate(ReadHandler);
                    return pointer;
                }, 0);
            }
            finally
            {
                CefReference.Release(request);
                CefReference.Release(frame);
                CefReference.Release(browser);
            }
        }

        private static int Open(nint self, nint request, nint handle, nint callback)
        {
            try
            {
                *(int*)handle = 1;
                return 1;
            }
            finally
            {
                CefReference.Release(request);
                CefReference.Release(callback);
            }
        }

        private static void Headers(nint self, nint response, nint length, nint redirect)
        {
            try
            {
                var headers = (cef_response_t*)response;
                const string mimeType = "text/html";
                fixed (char* mime = mimeType)
                {
                    var value = CefStrings.Borrow(mime, mimeType.Length);
                    headers->set_mime_type_fn(response, (nint)(&value));
                }
                headers->set_status_fn(response, 200);
                *(long*)length = Page.Length;
            }
            finally { CefReference.Release(response); }
        }

        private static int Read(nint self, nint buffer, int maximum, nint actual, nint callback)
        {
            try
            {
                *(int*)actual = 0;
                return CefCallbackObject.Invoke<Resource, int>(self, "read_scheme_resource", 0, state =>
                {
                    int bytes = Math.Min(maximum, Page.Length - state.Offset);
                    if (bytes <= 0) { return 0; }
                    Marshal.Copy(Page, state.Offset, buffer, bytes);
                    state.Offset += bytes;
                    *(int*)actual = bytes;
                    return 1;
                }, 0);
            }
            finally { CefReference.Release(callback); }
        }

        private sealed class Resource
        {
            internal int Offset;
        }
    }
}
