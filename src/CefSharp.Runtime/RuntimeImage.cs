using Backend.Cef;
using Backend.Cef.Interop;
using CefSharp.Enums;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace CefSharp.Core
{
    internal sealed unsafe class RuntimeImage(nint pointer) : IImage
    {
        private readonly CefReference image = CefReference.Take(pointer);
        ~RuntimeImage() => image.Dispose();

        public int Width => image.Use(p => checked((int)((cef_image_t*)p)->get_width_fn(p)));
        public int Height => image.Use(p => checked((int)((cef_image_t*)p)->get_height_fn(p)));
        public bool IsEmpty => image.Use(p => ((cef_image_t*)p)->is_empty_fn(p) != 0);
        public bool IsSame(IImage that) => that is RuntimeImage other && image.Use(p => other.image.Use(q =>
        {
            CefReference.AddRef(q);
            return ((cef_image_t*)p)->is_same_fn(p, q) != 0;
        }));
        public bool HasRepresentation(float scale) => image.Use(p => ((cef_image_t*)p)->has_representation_fn(p, scale) != 0);
        public bool RemoveRepresentation(float scale) => image.Use(p => ((cef_image_t*)p)->remove_representation_fn(p, scale) != 0);

        public bool GetRepresentationInfo(float scale, out float actual, out int width, out int height)
        {
            var result = image.Use(p =>
            {
                float factor = 0;
                int w = 0, h = 0;
                bool ok = ((cef_image_t*)p)->get_representation_info_fn(p, scale, (nint)(&factor), (nint)(&w), (nint)(&h)) != 0;
                return (ok, factor, w, h);
            });
            actual = result.factor;
            width = result.w;
            height = result.h;
            return result.ok;
        }

        public byte[]? GetAsBitmap(float scale, ColorType color, AlphaType alpha, out int width, out int height) =>
            Read((p, w, h) => ((cef_image_t*)p)->get_as_bitmap_fn(p, scale, (cef_color_type_t)color, (cef_alpha_type_t)alpha, w, h), out width, out height);
        public byte[]? GetAsJPEG(float scale, int quality, out int width, out int height) =>
            Read((p, w, h) => ((cef_image_t*)p)->get_as_jpeg_fn(p, scale, quality, w, h), out width, out height);
        public byte[]? GetAsPNG(float scale, bool transparent, out int width, out int height) =>
            Read((p, w, h) => ((cef_image_t*)p)->get_as_png_fn(p, scale, transparent ? 1 : 0, w, h), out width, out height);

        private byte[]? Read(Func<nint, nint, nint, nint> encode, out int width, out int height)
        {
            var result = image.Use(p =>
            {
                int w = 0, h = 0;
                nint data = encode(p, (nint)(&w), (nint)(&h));
                return (data, w, h);
            });
            width = result.w;
            height = result.h;
            if (result.data == 0) { return null; }
            using var binary = CefReference.Take(result.data);
            var value = (cef_binary_value_t*)result.data;
            nuint size = value->get_size_fn(result.data);
            var bytes = new byte[checked((int)size)];
            fixed (byte* buffer = bytes)
            {
                if (value->get_data_fn(result.data, (nint)buffer, size, 0) != size)
                    throw new InvalidOperationException("Incomplete image data.");
            }
            return bytes;
        }
    }
}
