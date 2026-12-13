using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;

namespace CefSharp.Core
{
    public sealed unsafe class PostData : IPostData
    {
        private readonly CefReference native;
        public PostData() : this(NativeMethods.cef_post_data_create()) { }
        internal PostData(nint owned) => native = CefReference.Take(owned);
        internal nint Transfer() => native.Use(p => { CefReference.AddRef(p); return p; });
        public bool IsDisposed => native.IsDisposed;
        public bool IsReadOnly => native.Use(p => ((cef_post_data_t*)p)->is_read_only_fn(p) != 0);
        public bool HasExcludedElements => native.Use(p => ((cef_post_data_t*)p)->has_excluded_elements_fn(p) != 0);
        public IPostData UnWrap() => this;
        public IPostDataElement CreatePostDataElement() => new PostDataElement();
        public IList<IPostDataElement> Elements => native.Use(p =>
        {
            var data = (cef_post_data_t*)p;
            nuint count = data->get_element_count_fn(p);
            var elements = new nint[checked((int)count)];
            fixed (nint* items = elements) { data->get_elements_fn(p, (nint)(&count), (nint)items); }
            var result = new List<IPostDataElement>();
            for (int i = 0; i < (int)count; i++) { result.Add(new PostDataElement(elements[i])); }
            return result;
        });
        public bool AddElement(IPostDataElement element) => native.Use(p =>
            ((cef_post_data_t*)p)->add_element_fn(p, ((PostDataElement)element.UnWrap()).Transfer()) != 0);
        public bool RemoveElement(IPostDataElement element) => native.Use(p =>
            ((cef_post_data_t*)p)->remove_element_fn(p, ((PostDataElement)element.UnWrap()).Transfer()) != 0);
        public void RemoveElements() => native.Use(p => { ((cef_post_data_t*)p)->remove_elements_fn(p); return 0; });
        public void Dispose() => native.Dispose();
    }

    public sealed unsafe class PostDataElement : IPostDataElement
    {
        private readonly CefReference native;
        public PostDataElement() : this(NativeMethods.cef_post_data_element_create()) { }
        internal PostDataElement(nint owned) => native = CefReference.Take(owned);
        internal nint Transfer() => native.Use(p => { CefReference.AddRef(p); return p; });
        public bool IsReadOnly => native.Use(p => ((cef_post_data_element_t*)p)->is_read_only_fn(p) != 0);
        public PostDataElementType Type => native.Use(p => (PostDataElementType)((cef_post_data_element_t*)p)->get_type_fn(p));
        public IPostDataElement UnWrap() => this;
        public void Dispose() => native.Dispose();
        public void SetToEmpty() => native.Use(p => { ((cef_post_data_element_t*)p)->set_to_empty_fn(p); return 0; });
        public string File
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_post_data_element_t*)p)->get_file_fn(p)) ?? string.Empty);
            set => native.Use(p =>
            {
                MessageHeaders.WithString(value, file => ((cef_post_data_element_t*)p)->set_to_file_fn(p, file));
                return 0;
            });
        }
        public byte[] Bytes
        {
            get => native.Use(p =>
            {
                var element = (cef_post_data_element_t*)p;
                nuint count = element->get_bytes_count_fn(p);
                var bytes = new byte[checked((int)count)];
                fixed (byte* buffer = bytes)
                {
                    if (element->get_bytes_fn(p, count, (nint)buffer) != count) { throw new InvalidOperationException("Incomplete POST data."); }
                }
                return bytes;
            });
            set => native.Use(p =>
            {
                fixed (byte* buffer = value)
                {
                    ((cef_post_data_element_t*)p)->set_to_bytes_fn(p, (nuint)value.Length, (nint)buffer);
                }
                return 0;
            });
        }
    }
}
