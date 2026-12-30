using Backend.Cef;
using Backend.Cef.Interop;
using System;
using System.Collections.Generic;

namespace CefSharp.Core
{
    /// <summary>Wraps the native CEF collection of elements in an HTTP request body.</summary>
    public unsafe class PostData : CefSharp.Internals.CefWrapper, IPostData
    {
        internal override bool Released => native == null || native.IsDisposed;

        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~PostData() => Dispose(false);

        private readonly CefReference native;

        private readonly object gate = new();
        private List<IPostDataElement>? elements;

        /// <summary>Creates an empty CEF request body.</summary>
        public PostData() : this(NativeMethods.cef_post_data_create()) { }
        internal PostData(nint owned) => native = CefReference.Take(owned);
        internal nint Transfer() => native.Use(p => { CefReference.AddRef(p); return p; });

        /// <summary>Gets whether CEF allows changes to the collection.</summary>
        public virtual bool IsReadOnly => native.Use(p => ((cef_post_data_t*)p)->is_read_only_fn(p) != 0);

        /// <summary>Gets whether the request body contains elements that CEF omitted from <see cref="Elements"/>.</summary>
        public virtual bool HasExcludedElements => native.Use(p => ((cef_post_data_t*)p)->has_excluded_elements_fn(p) != 0);

        /// <summary>Returns the underlying request body.</summary>
        /// <returns>This instance.</returns>
        public virtual IPostData UnWrap() => this;

        /// <summary>Creates an empty element that can be added to the request body.</summary>
        /// <returns>A new element owned by the caller.</returns>
        public virtual IPostDataElement CreatePostDataElement() => new PostDataElement();

        /// <summary>Gets a read-only view of the elements owned by this wrapper.</summary>
        public virtual IList<IPostDataElement> Elements
        {
            get { lock (gate) { return GetElements().AsReadOnly(); } }
        }

        private List<IPostDataElement> GetElements() => native.Use(p => elements ??= ReadElements(p));

        private static List<IPostDataElement> ReadElements(nint p)
        {
            var data = (cef_post_data_t*)p;
            nuint count = data->get_element_count_fn(p);
            var elements = new nint[checked((int)count)];
            fixed (nint* items = elements) { data->get_elements_fn(p, (nint)(&count), (nint)items); }
            var result = new List<IPostDataElement>();
            for (int i = 0; i < (int)count; i++) { result.Add(new PostDataElement(elements[i])); }
            return result;
        }

        private void CheckWritable()
        {
            if (IsReadOnly) { throw new Exception("This IPostDataWrapper is readonly and cannot be modified."); }
        }

        /// <summary>Adds a CEF element to the request body.</summary>
        /// <param name="element">The element to add.</param>
        /// <returns><see langword="true"/> if CEF added the element.</returns>
        public virtual bool AddElement(IPostDataElement element)
        {
            lock (gate)
            {
                CheckWritable();
                var items = GetElements();
                if (items.Contains(element)) { return false; }
                var wrapper = (PostDataElement)element.UnWrap();
                if (!native.Use(p => ((cef_post_data_t*)p)->add_element_fn(p, wrapper.Transfer()) != 0)) { return false; }
                items.Add(element);
                return true;
            }
        }

        /// <summary>Removes a CEF element from the request body.</summary>
        /// <param name="element">The element to remove.</param>
        /// <returns><see langword="true"/> if CEF removed the element.</returns>
        public virtual bool RemoveElement(IPostDataElement element)
        {
            lock (gate)
            {
                CheckWritable();
                var items = GetElements();
                if (!items.Contains(element)) { return false; }
                var wrapper = (PostDataElement)element.UnWrap();
                if (!native.Use(p => ((cef_post_data_t*)p)->remove_element_fn(p, wrapper.Transfer()) != 0)) { return false; }
                items.Remove(element);
                return true;
            }
        }

        /// <summary>Removes all elements from the request body.</summary>
        public virtual void RemoveElements()
        {
            lock (gate)
            {
                CheckWritable();
                // CefSharp clears the native upload but retains the materialized managed view.
                native.Use(p => { ((cef_post_data_t*)p)->remove_elements_fn(p); return 0; });
            }
        }

        /// <summary>Releases this wrapper's native request body reference.</summary>
        public void Dispose()
        {
            Dispose(true);
            System.GC.SuppressFinalize(this);
        }

        /// <summary>Releases resources held by this wrapper.</summary>
        /// <param name="disposing">Whether disposal was explicitly requested.</param>
        protected virtual void Dispose(bool disposing)
        {
            _disposed = true;
            if (native == null) { return; }
            List<IPostDataElement>? owned;
            lock (gate)
            {
                native.Dispose();
                owned = elements;
                elements = null;
            }
            if (disposing && owned != null)
            {
                foreach (var item in owned) { item.Dispose(); }
            }
        }
    }

    /// <summary>Represents an empty, file-backed or byte-backed element of a CEF request body.</summary>
    public unsafe class PostDataElement : CefSharp.Internals.CefWrapper, IPostDataElement
    {
        internal override bool Released => native == null || native.IsDisposed;

        /// <summary>Runs the disposal hook when explicit disposal was skipped.</summary>
        ~PostDataElement() => Dispose(false);

        private readonly CefReference native;

        /// <summary>Creates an empty request body element.</summary>
        public PostDataElement() : this(NativeMethods.cef_post_data_element_create()) { }
        internal PostDataElement(nint owned) => native = CefReference.Take(owned);
        internal nint Transfer() => native.Use(p => { CefReference.AddRef(p); return p; });

        /// <summary>Gets whether CEF allows changes to this element.</summary>
        public virtual bool IsReadOnly => native.Use(p => ((cef_post_data_element_t*)p)->is_read_only_fn(p) != 0);

        /// <summary>Gets the current storage type of the element.</summary>
        public virtual PostDataElementType Type => native.Use(p => (PostDataElementType)((cef_post_data_element_t*)p)->get_type_fn(p));

        /// <summary>Returns the underlying request body element.</summary>
        /// <returns>This instance.</returns>
        public virtual IPostDataElement UnWrap() => this;

        /// <summary>Releases this wrapper's native element reference.</summary>
        public void Dispose()
        {
            Dispose(true);
            System.GC.SuppressFinalize(this);
        }

        /// <summary>Releases resources held by this wrapper.</summary>
        /// <param name="disposing">Whether disposal was explicitly requested.</param>
        protected virtual void Dispose(bool disposing)
        {
            _disposed = true;
            native?.Dispose();
        }

        /// <summary>Clears the element and sets its type to empty.</summary>
        public virtual void SetToEmpty() => native.Use(p => { ((cef_post_data_element_t*)p)->set_to_empty_fn(p); return 0; });

        /// <summary>Gets the file path for a file-backed element. Setting a path makes this a file-backed element.</summary>
        public virtual string File
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_post_data_element_t*)p)->get_file_fn(p)) ?? string.Empty);
            set => native.Use(p =>
            {
                MessageHeaders.WithString(value, file => ((cef_post_data_element_t*)p)->set_to_file_fn(p, file));
                return 0;
            });
        }

        /// <summary>Gets a managed copy of the element bytes. Setting the value replaces the contents with a byte-backed element.</summary>
        public virtual byte[] Bytes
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
