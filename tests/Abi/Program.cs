using Backend.Cef.Interop;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Backend.Cef.Tests
{
    internal static unsafe class Program
    {
        private const string Probe = "cef_abi_probe";

        [StructLayout(LayoutKind.Sequential)]
        private struct Table
        {
            internal nint Call;
            internal int Bias;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Callback(Table* self, int* value);

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern int probe_invoke(Table* self, int value);

        [DllImport(Probe, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        private static extern Table* probe_get_table();

        private static void Main(string[] args)
        {
            if (IntPtr.Size != 8 || args.Length != 1)
            {
                throw new ArgumentException("Usage: Abi <native-probe-path> (64-bit process required).");
            }

#if NET8_0_OR_GREATER
            NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, (name, _, _) =>
                name == Probe ? NativeLibrary.Load(Path.GetFullPath(args[0])) : IntPtr.Zero);
#endif
            var expected = GeneratedLayout.Read();
            foreach (var entry in expected)
            {
                Console.WriteLine($"{entry.Key}={entry.Value}");
            }

            Table* native = probe_get_table();
            var value = 12;
#if NET8_0_OR_GREATER
            var call = (delegate* unmanaged<Table*, int*, int>)native->Call;
#else
            var call = (delegate* unmanaged[Stdcall]<Table*, int*, int>)native->Call;
#endif
            if (call(native, &value) != -18)
            {
                throw new InvalidOperationException("Native table call did not preserve self, pointer argument and result.");
            }

            Table managed = new Table { Bias = -19 };
#if NET8_0_OR_GREATER
            managed.Call = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? (nint)(delegate* unmanaged[Stdcall]<Table*, int*, int>)&AddBiasWindows
                : (nint)(delegate* unmanaged[Cdecl]<Table*, int*, int>)&AddBiasUnix;
#else
            Callback callback = AddBias;
            managed.Call = Marshal.GetFunctionPointerForDelegate(callback);
#endif
            int result = probe_invoke(&managed, 7);
#if NET462
            GC.KeepAlive(callback);
#endif
            if (result != -12)
            {
                throw new InvalidOperationException("Managed callback did not preserve self, pointer argument and result.");
            }
        }

#if NET8_0_OR_GREATER
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static int AddBiasWindows(Table* self, int* value) => AddBias(self, value);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int AddBiasUnix(Table* self, int* value) => AddBias(self, value);
#endif

        private static int AddBias(Table* self, int* value) => self->Bias + *value;
    }
}
