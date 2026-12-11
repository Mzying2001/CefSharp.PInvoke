using Backend.Cef.Interop;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Backend.Cef.Tests
{
    internal static unsafe partial class Program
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
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length == 2 && args[0] == "load")
            {
                try
                {
                    LoadAndCheckStrings(args[1]);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception.Message);
                    Environment.ExitCode = 1;
                }
                return;
            }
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
            CheckLifetime();
        }

#if NET8_0_OR_GREATER
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static int AddBiasWindows(Table* self, int* value) => AddBias(self, value);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int AddBiasUnix(Table* self, int* value) => AddBias(self, value);
#endif

        private static int AddBias(Table* self, int* value) => self->Bias + *value;

        private static void LoadAndCheckStrings(string root)
        {
            string path = CefLibrary.Load(root);
            if (CefLibrary.Load(root) != path || NativeMethods.cef_version_info(0) <= 0)
            {
                throw new InvalidOperationException("CEF version query failed.");
            }

            string[] samples = { "", "nul\0here", "emoji \U0001F600", "中文/測試" };
            foreach (string input in samples)
            {
                cef_string_utf16_t copy = default;
                CefStrings.CopyTo(input, &copy);
                RequireEqual(input, CefStrings.TakeOutput(&copy));

                nint userFree = NativeMethods.cef_string_userfree_utf16_alloc();
                if (userFree == 0)
                {
                    throw new InvalidOperationException("CEF could not allocate a userfree string.");
                }
                try
                {
                    CefStrings.CopyTo(input, (cef_string_utf16_t*)userFree);
                }
                catch
                {
                    NativeMethods.cef_string_userfree_utf16_free(userFree);
                    throw;
                }
                RequireEqual(input, CefStrings.TakeUserFree(userFree));
            }

            foreach (CefStringContainerKind kind in Enum.GetValues(typeof(CefStringContainerKind)))
            {
                using var container = new CefStringContainer(kind);
                for (int index = 0; index < samples.Length; index++)
                {
                    container.Append(samples[index], kind == CefStringContainerKind.MultiMap ? "同じ" : $"键{index}");
                }
                if (container.Count != samples.Length)
                {
                    throw new InvalidOperationException($"String {kind} returned the wrong count.");
                }
                for (int index = 0; index < samples.Length; index++)
                {
                    RequireEqual(samples[index], container.GetValue(index));
                }
                container.Dispose();
            }

            string frameworks = CefLibrary.MacFrameworkRoot("/Smoke.app/Contents/MacOS/Smoke", false);
            string helperFrameworks = CefLibrary.MacFrameworkRoot(
                "/Smoke.app/Contents/Frameworks/Smoke Helper.app/Contents/MacOS/Smoke Helper", true);
            if (frameworks != helperFrameworks)
            {
                throw new InvalidOperationException("Main and helper paths resolve to different framework directories.");
            }
            Console.WriteLine(path);
        }

        private static void RequireEqual(string expected, string? actual)
        {
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("CEF UTF-16 round trip changed the input.");
            }
        }
    }
}
