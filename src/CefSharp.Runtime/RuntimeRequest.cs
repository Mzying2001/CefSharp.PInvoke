using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Specialized;

namespace CefSharp.Core
{
#if NETFRAMEWORK
    public
#else
    internal
#endif
    sealed unsafe class Request : IRequest
    {
        private readonly CefReference native;
#if NETFRAMEWORK
        private PostData? post;
        public Request() => native = CefReference.Take(NativeMethods.cef_request_create());
        internal nint Transfer() => native.Use(p => { CefReference.AddRef(p); return p; });
#endif
        internal Request(nint borrowed) => native = CefReference.Retain(borrowed);
        public bool IsDisposed => native.IsDisposed;
        public bool IsReadOnly => Read((value, self) => value->is_read_only_fn(self) != 0);
        public ulong Identifier => Read((value, self) => value->get_identifier_fn(self));
        public ResourceType ResourceType => Read((value, self) => (ResourceType)value->get_resource_type_fn(self));
        public TransitionType TransitionType => Read((value, self) => (TransitionType)value->get_transition_type_fn(self));
        public ReferrerPolicy ReferrerPolicy => Read((value, self) => (ReferrerPolicy)value->get_referrer_policy_fn(self));
        public string ReferrerUrl => Read((value, self) => CefStrings.TakeUserFree(value->get_referrer_url_fn(self)) ?? string.Empty);
        public string Url
        {
            get => Read((value, self) => CefStrings.TakeUserFree(value->get_url_fn(self)) ?? string.Empty);
            set => Write((request, self) => MessageHeaders.WithString(value, text => request->set_url_fn(self, text)));
        }
        public string Method
        {
            get => Read((value, self) => CefStrings.TakeUserFree(value->get_method_fn(self)) ?? string.Empty);
            set => Write((request, self) => MessageHeaders.WithString(value, text => request->set_method_fn(self, text)));
        }
        public UrlRequestFlags Flags
        {
            get => Read((value, self) => (UrlRequestFlags)value->get_flags_fn(self));
            set => Write((request, self) => request->set_flags_fn(self, (int)value));
        }
        public NameValueCollection Headers
        {
            get => Read((value, self) => MessageHeaders.Read(map => value->get_header_map_fn(self, map)));
            set => Write((request, self) => MessageHeaders.Write(value, map => request->set_header_map_fn(self, map)));
        }
        public string? GetHeaderByName(string name) => Read((request, self) =>
            MessageHeaders.WithString(name, text => CefStrings.TakeUserFree(request->get_header_by_name_fn(self, text))));
        public void SetHeaderByName(string name, string value, bool overwrite) => Write((request, self) =>
            MessageHeaders.WithString(name, key => MessageHeaders.WithString(value,
                text => request->set_header_by_name_fn(self, key, text, overwrite ? 1 : 0))));
        public void SetReferrer(string url, ReferrerPolicy policy) => Write((request, self) =>
            MessageHeaders.WithString(url, text => request->set_referrer_fn(self, text, (cef_referrer_policy_t)policy)));

#if NETFRAMEWORK
        public IPostData? PostData
        {
            get
            {
                if (post != null && !post.IsDisposed) { return post; }
                nint data = Read((value, self) => value->get_post_data_fn(self));
                return post = data == 0 ? null : new PostData(data);
            }
            set
            {
                var data = value == null ? null : value.UnWrap() as PostData ??
                    throw new ArgumentException("Expected CEF post data.", nameof(value));
                Write((request, self) => request->set_post_data_fn(self, data?.Transfer() ?? 0));
                post?.Dispose();
                post = null;
            }
        }
        public void InitializePostData()
        {
            using var data = new PostData();
            PostData = data;
        }
        public IRequest UnWrap() => this;
        public void Dispose()
        {
            post?.Dispose();
            native.Dispose();
        }

#else
        public IPostData? PostData
        {
            get => Read<IPostData?>((value, self) =>
            {
                nint data = value->get_post_data_fn(self);
                if (data == 0) { return null; }
                CefReference.Release(data);
                throw new NotSupportedException("Request post data is not supported.");
            });
            set => throw new NotSupportedException("Request post data is not supported.");
        }
        public void InitializePostData() => throw new NotSupportedException("Request post data is not supported.");
        public IRequest UnWrap() => this;
        public void Dispose() => native.Dispose();
#endif

        private delegate T RequestReader<T>(cef_request_t* request, nint self);
        private delegate void RequestWriter(cef_request_t* request, nint self);
        private T Read<T>(RequestReader<T> read) => native.Use(self => read((cef_request_t*)self, self));
        private void Write(RequestWriter write) => Read((request, self) =>
        {
            if (request->is_read_only_fn(self) != 0) { throw new InvalidOperationException("Request is read-only."); }
            write(request, self);
            return 0;
        });
    }

    internal sealed unsafe class RuntimeResponse(nint borrowed) : IResponse
    {
        private readonly CefReference native = CefReference.Retain(borrowed);
        public bool IsReadOnly => Read((value, self) => value->is_read_only_fn(self) != 0);
        internal bool IsDisposed => native.IsDisposed;
        public int StatusCode
        {
            get => Read((value, self) => value->get_status_fn(self));
            set => Write((response, self) => response->set_status_fn(self, value));
        }
        public CefErrorCode ErrorCode
        {
            get => Read((value, self) => (CefErrorCode)value->get_error_fn(self));
            set => Write((response, self) => response->set_error_fn(self, (cef_errorcode_t)value));
        }
        public string StatusText
        {
            get => Read((value, self) => CefStrings.TakeUserFree(value->get_status_text_fn(self)) ?? string.Empty);
            set => Write((response, self) => MessageHeaders.WithString(value, text => response->set_status_text_fn(self, text)));
        }
        public string MimeType
        {
            get => Read((value, self) => CefStrings.TakeUserFree(value->get_mime_type_fn(self)) ?? string.Empty);
            set => Write((response, self) => MessageHeaders.WithString(value, text => response->set_mime_type_fn(self, text)));
        }
        public string Charset
        {
            get => Read((value, self) => CefStrings.TakeUserFree(value->get_charset_fn(self)) ?? string.Empty);
            set => Write((response, self) => MessageHeaders.WithString(value, text => response->set_charset_fn(self, text)));
        }
        public NameValueCollection Headers
        {
            get => Read((value, self) => MessageHeaders.Read(map => value->get_header_map_fn(self, map)));
            set => Write((response, self) => MessageHeaders.Write(value, map => response->set_header_map_fn(self, map)));
        }
        public string? GetHeaderByName(string name) => Read((response, self) =>
            MessageHeaders.WithString(name, text => CefStrings.TakeUserFree(response->get_header_by_name_fn(self, text))));
        public void SetHeaderByName(string name, string value, bool overwrite) => Write((response, self) =>
            MessageHeaders.WithString(name, key => MessageHeaders.WithString(value,
                text => response->set_header_by_name_fn(self, key, text, overwrite ? 1 : 0))));
        public void Dispose() => native.Dispose();

        private delegate T ResponseReader<T>(cef_response_t* response, nint self);
        private delegate void ResponseWriter(cef_response_t* response, nint self);
        private T Read<T>(ResponseReader<T> read) => native.Use(self => read((cef_response_t*)self, self));
        private void Write(ResponseWriter write) => Read((response, self) =>
        {
            if (response->is_read_only_fn(self) != 0) { throw new InvalidOperationException("Response is read-only."); }
            write(response, self);
            return 0;
        });
    }

    internal static unsafe class MessageHeaders
    {
        internal static T WithString<T>(string? value, Func<nint, T> invoke)
        {
            fixed (char* text = value)
            {
                var native = CefStrings.Borrow(text, value?.Length ?? 0);
                return invoke((nint)(&native));
            }
        }

        internal static void WithString(string? value, Action<nint> invoke) =>
            WithString(value, text => { invoke(text); return 0; });

        internal static NameValueCollection Read(Action<nint> fill)
        {
            nint map = NativeMethods.cef_string_multimap_alloc();
            try
            {
                fill(map);
                var headers = new NameValueCollection();
                nuint count = NativeMethods.cef_string_multimap_size(map);
                for (nuint i = 0; i < count; i++)
                {
                    cef_string_utf16_t key = default, value = default;
                    NativeMethods.cef_string_multimap_key(map, i, (nint)(&key));
                    NativeMethods.cef_string_multimap_value(map, i, (nint)(&value));
                    headers.Add(CefStrings.TakeOutput(&key), CefStrings.TakeOutput(&value));
                }
                return headers;
            }
            finally { NativeMethods.cef_string_multimap_free(map); }
        }

        internal static void Write(NameValueCollection headers, Action<nint> apply)
        {
            if (headers == null) { throw new ArgumentNullException(nameof(headers)); }
            nint map = NativeMethods.cef_string_multimap_alloc();
            try
            {
                foreach (string? key in headers.AllKeys)
                {
                    if (key == null) { continue; }
                    foreach (string value in headers.GetValues(key) ?? Array.Empty<string>())
                    {
                        WithString(key, name => WithString(value, text => NativeMethods.cef_string_multimap_append(map, name, text)));
                    }
                }
                apply(map);
            }
            finally { NativeMethods.cef_string_multimap_free(map); }
        }
    }
}
