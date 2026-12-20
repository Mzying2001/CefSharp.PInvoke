using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Structs;
using System.IO;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    /// <summary>CEF drag payload. Type flags describe the payload at creation or cloning.</summary>
    public unsafe class DragData : CefSharp.Internals.CefWrapper, IDragData
    {
        internal override bool Released => native == null || native.IsDisposed;

        private readonly CefReference native;

        internal DragData(nint pointer)
        {
            native = CefReference.Take(pointer);
            var data = (cef_drag_data_t*)pointer;
            IsReadOnly = data->is_read_only_fn(pointer) != 0;
            IsFile = data->is_file_fn(pointer) != 0;
            IsFragment = data->is_fragment_fn(pointer) != 0;
            IsLink = data->is_link_fn(pointer) != 0;
            FileName = CefStrings.TakeUserFree(data->get_file_name_fn(pointer)) ?? string.Empty;
        }

        /// <summary>Creates a writable payload.</summary>
        public static IDragData Create() => new DragData(NativeMethods.cef_drag_data_create());
        /// <inheritdoc/>
        public virtual IDragData Clone() => native.Use(p => new DragData(((cef_drag_data_t*)p)->clone_fn(p)));
        /// <inheritdoc/>
        public virtual bool IsReadOnly { get; set; }
        /// <inheritdoc/>
        public virtual bool IsFile { get; set; }
        /// <inheritdoc/>
        public virtual bool IsFragment { get; set; }
        /// <inheritdoc/>
        public virtual bool IsLink { get; set; }
        /// <inheritdoc/>
        public virtual string FileName { get; set; }
        /// <inheritdoc/>
        public virtual bool HasImage => native.Use(p => ((cef_drag_data_t*)p)->has_image_fn(p) != 0);
        /// <inheritdoc/>
        public virtual IImage? Image => native.Use(p =>
        {
            nint image = ((cef_drag_data_t*)p)->get_image_fn(p);
            return image == 0 ? null : new RuntimeImage(image);
        });
        /// <inheritdoc/>
        public virtual Point ImageHotspot => new Point(0, 0);
        /// <inheritdoc/>
        public virtual IList<string> FileNames => Files(false);
        /// <inheritdoc/>
        public virtual IList<string> FilePaths => Files(true);

        private List<string> Files(bool paths) => native.Use(p =>
        {
            using var list = new CefStringContainer(CefStringContainerKind.List);
            var data = (cef_drag_data_t*)p;
            if (paths) { data->get_file_paths_fn(p, list.Handle); }
            else { data->get_file_names_fn(p, list.Handle); }
            return FileChoice.ReadList(list.Handle);
        });

        internal T Use<T>(Func<nint, T> action) => native.Use(action);
        private void Change(Action<nint> action) => native.Use(p =>
        {
            if (((cef_drag_data_t*)p)->is_read_only_fn(p) == 0) { action(p); }
            return 0;
        });

        private void Set(string value, Action<nint, nint> setter) => Change(p =>
        {
            fixed (char* buffer = value)
            {
                var text = CefStrings.Borrow(buffer, value?.Length ?? 0);
                setter(p, (nint)(&text));
            }
        });

        /// <inheritdoc/>
        public virtual string FragmentBaseUrl
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_drag_data_t*)p)->get_fragment_base_url_fn(p)) ?? string.Empty);
            set => Set(value, (p, text) => ((cef_drag_data_t*)p)->set_fragment_base_url_fn(p, text));
        }

        /// <inheritdoc/>
        public virtual string FragmentHtml
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_drag_data_t*)p)->get_fragment_html_fn(p)) ?? string.Empty);
            set => Set(value, (p, text) => ((cef_drag_data_t*)p)->set_fragment_html_fn(p, text));
        }

        /// <inheritdoc/>
        public virtual string FragmentText
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_drag_data_t*)p)->get_fragment_text_fn(p)) ?? string.Empty);
            set => Set(value, (p, text) => ((cef_drag_data_t*)p)->set_fragment_text_fn(p, text));
        }

        /// <inheritdoc/>
        public virtual string LinkMetaData
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_drag_data_t*)p)->get_link_metadata_fn(p)) ?? string.Empty);
            set => Set(value, (p, text) => ((cef_drag_data_t*)p)->set_link_metadata_fn(p, text));
        }

        /// <inheritdoc/>
        public virtual string LinkTitle
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_drag_data_t*)p)->get_link_title_fn(p)) ?? string.Empty);
            set => Set(value, (p, text) => ((cef_drag_data_t*)p)->set_link_title_fn(p, text));
        }

        /// <inheritdoc/>
        public virtual string LinkUrl
        {
            get => native.Use(p => CefStrings.TakeUserFree(((cef_drag_data_t*)p)->get_link_url_fn(p)) ?? string.Empty);
            set => Set(value, (p, text) => ((cef_drag_data_t*)p)->set_link_url_fn(p, text));
        }

        /// <inheritdoc/>
        public virtual void AddFile(string path, string? displayName) => Change(p =>
        {
            fixed (char* file = path, label = displayName)
            {
                var name = CefStrings.Borrow(file, path.Length);
                var text = CefStrings.Borrow(label, displayName?.Length ?? 0);
                ((cef_drag_data_t*)p)->add_file_fn(p, (nint)(&name), (nint)(&text));
            }
        });

        /// <inheritdoc/>
        public virtual void ResetFileContents() => Change(p => ((cef_drag_data_t*)p)->reset_file_contents_fn(p));
        /// <inheritdoc/>
        public virtual void ClearFilenames() => Change(p => ((cef_drag_data_t*)p)->clear_filenames_fn(p));
        /// <inheritdoc/>
        public virtual long GetFileContents(Stream? stream) => native.Use(p =>
        {
            nint writer = 0;
            if (stream != null)
            {
                nint handler = CefCallbackObject.Create<cef_write_handler_t>(new Destination(stream));
                var sink = (cef_write_handler_t*)handler;
                sink->write = Marshal.GetFunctionPointerForDelegate(Write);
                sink->seek = Marshal.GetFunctionPointerForDelegate(Seek);
                sink->tell = Marshal.GetFunctionPointerForDelegate(Tell);
                sink->flush = Marshal.GetFunctionPointerForDelegate(Flush);
                sink->may_block = Marshal.GetFunctionPointerForDelegate(MayBlock);
                writer = NativeMethods.cef_stream_writer_create_for_handler(handler);
            }
            return checked((long)((cef_drag_data_t*)p)->get_file_contents_fn(p, writer));
        });

        private sealed record Destination(Stream Stream);
        private delegate nuint Writer(nint self, nint data, nuint size, nuint count);
        private delegate int SeekCallback(nint self, long offset, int origin);
        private delegate long TellCallback(nint self);
        private delegate int Status(nint self);
        private static readonly Writer Write = (self, data, size, count) =>
            CefCallbackObject.Invoke<Destination, nuint>(self, "drag write", 0, target =>
            {
                target.Stream.Write(new ReadOnlySpan<byte>((void*)data, checked((int)(size * count))));
                return count;
            }, 0);
        private static readonly SeekCallback Seek = (self, offset, origin) =>
            CefCallbackObject.Invoke<Destination, int>(self, "drag seek", 0, target =>
            {
                if (!target.Stream.CanSeek) { return -1; }
                target.Stream.Seek(offset, (SeekOrigin)origin);
                return 0;
            }, -1);
        private static readonly TellCallback Tell = self => CefCallbackObject.Invoke<Destination, long>(
            self, "drag position", 0, target => target.Stream.CanSeek ? target.Stream.Position : -1, -1);
        private static readonly Status Flush = self => CefCallbackObject.Invoke<Destination, int>(
            self, "drag flush", 0, target => { target.Stream.Flush(); return 0; }, -1);
        private static readonly Status MayBlock = _ => 1;

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>Releases the CEF payload reference.</summary>
        protected virtual void Dispose(bool disposing)
        {
            _disposed = true;
            native?.Dispose();
        }
        /// <summary>Releases an abandoned drag payload.</summary>
        ~DragData() => Dispose(false);
    }
}
