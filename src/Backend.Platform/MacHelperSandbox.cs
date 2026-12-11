#if CEF_MAC
using Backend.Cef.Interop;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Backend.Platform
{
    internal sealed unsafe class MacHelperSandbox : IDisposable
    {
        private readonly nint library;
        private readonly nint context;
        private readonly delegate* unmanaged[Cdecl]<nint, void> destroy;

        private MacHelperSandbox(nint library, nint context, delegate* unmanaged[Cdecl]<nint, void> destroy)
        {
            this.library = library;
            this.context = context;
            this.destroy = destroy;
        }

        internal static MacHelperSandbox Initialize(string frameworkRoot, cef_main_args_t args)
        {
            string path = Path.Combine(frameworkRoot, "Chromium Embedded Framework.framework", "Libraries", "libcef_sandbox.dylib");
            nint library = NativeLibrary.Load(path);
            try
            {
                var initialize = (delegate* unmanaged[Cdecl]<int, nint, nint>)NativeLibrary.GetExport(library, "cef_sandbox_initialize");
                var destroy = (delegate* unmanaged[Cdecl]<nint, void>)NativeLibrary.GetExport(library, "cef_sandbox_destroy");
                nint context = initialize(args.argc, args.argv);
                if (context == 0)
                {
                    throw new InvalidOperationException($"CEF helper sandbox initialization failed in PID {Environment.ProcessId} using '{path}'.");
                }
                return new MacHelperSandbox(library, context, destroy);
            }
            catch
            {
                NativeLibrary.Free(library);
                throw;
            }
        }

        public void Dispose()
        {
            destroy(context);
            NativeLibrary.Free(library);
        }
    }
}
#endif
