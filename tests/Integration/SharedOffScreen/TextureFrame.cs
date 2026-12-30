using CefSharp;
using CefSharp.Enums;
using CefSharp.Structs;
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace SharedOffScreen
{
    public sealed class TextureFrame
    {
        private readonly TaskCompletionSource<(string Mode, int Width, int Height)> first =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<(string Mode, int Width, int Height)> WaitAsync() => first.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Software(IntPtr buffer, int width, int height)
        {
            if (buffer != IntPtr.Zero && width > 0 && height > 0) { first.TrySetResult(("cpu", 0, 0)); }
        }

        public void Accelerated(Rect dirty, AcceleratedPaintInfo info)
        {
            if (first.Task.IsCompleted) { return; }
            try
            {
                if (!OperatingSystem.IsWindows() || !Cef.CurrentlyOnThread(CefThreadIds.TID_UI) ||
                    info.SharedTextureHandle == IntPtr.Zero || dirty.X < 0 || dirty.Y < 0 ||
                    dirty.Width <= 0 || dirty.Height <= 0)
                    throw new InvalidOperationException("Invalid accelerated frame");
                InspectTexture(info, dirty);
                first.TrySetResult(("texture:" + info.Format, dirty.Width, dirty.Height));
            }
            catch (Exception error) { first.TrySetException(error); }
        }

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, uint driver, IntPtr software, uint flags,
            IntPtr levels, uint count, uint sdk, out IntPtr device, IntPtr feature, IntPtr context);

        [StructLayout(LayoutKind.Sequential)]
        private struct Description
        {
            public uint Width, Height, MipLevels, ArraySize, Format, Samples, Quality, Usage, Bind, Access, Misc;
        }

        private delegate int OpenResource(IntPtr device, IntPtr handle, ref Guid iid, out IntPtr texture);
        private delegate void GetDescription(IntPtr texture, out Description description);

        private static T Method<T>(IntPtr instance, int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), index * IntPtr.Size));

        [SupportedOSPlatform("windows")]
        private static void InspectTexture(AcceleratedPaintInfo info, Rect dirty)
        {
            // D3D11_DRIVER_TYPE_HARDWARE, D3D11_SDK_VERSION. Never retain or close CEF's borrowed handle.
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0, IntPtr.Zero, 0, 7,
                out var device, IntPtr.Zero, IntPtr.Zero));
            IntPtr device1 = IntPtr.Zero, texture = IntPtr.Zero;
            try
            {
                var deviceId = new Guid("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686");
                var textureId = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, ref deviceId, out device1));
                // ID3D11Device1::OpenSharedResource1 for NT handles, OpenSharedResource for legacy handles.
                if (Method<OpenResource>(device1, 48)(device1, info.SharedTextureHandle, ref textureId, out texture) < 0)
                    Marshal.ThrowExceptionForHR(Method<OpenResource>(device, 28)(device, info.SharedTextureHandle, ref textureId, out texture));
                Method<GetDescription>(texture, 10)(texture, out var desc);
                var expected = info.Format switch
                {
                    ColorType.Bgra8888 => 87,
                    ColorType.Rgba8888 => 28,
                    _ => throw new InvalidOperationException("Unexpected shared texture format " + info.Format)
                };
                if (desc.Format != expected || dirty.X + (long)dirty.Width > desc.Width || dirty.Y + (long)dirty.Height > desc.Height)
                    throw new InvalidOperationException($"DXGI texture {desc.Width}x{desc.Height} format {desc.Format}, CEF {info.Format}");
            }
            finally
            {
                if (texture != IntPtr.Zero) { Marshal.Release(texture); }
                if (device1 != IntPtr.Zero) { Marshal.Release(device1); }
                Marshal.Release(device);
            }
        }
    }
}
