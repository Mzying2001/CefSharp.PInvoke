using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace Backend.Cef.Interop
{
    internal static unsafe class CefLibrary
    {
        private const string Framework = "Chromium Embedded Framework";
        private static readonly object Gate = new object();
        private static nint handle;
        private static string? loadedPath;
        private static IReadOnlyDictionary<string, nint>? exports;

        static CefLibrary()
        {
#if NET8_0_OR_GREATER
            NativeLibrary.SetDllImportResolver(typeof(CefLibrary).Assembly, (name, _, _) =>
            {
                if (name != NativeMethods.LibraryName)
                {
                    return 0;
                }

                lock (Gate)
                {
                    return handle != 0 ? handle : throw new InvalidOperationException("Load CEF before calling its API.");
                }
            });
#endif
        }

        internal static string LibraryPath(string installationRoot)
        {
            string relativePath = NativeMethods.Rid switch
            {
                "win-x64" => "libcef.dll",
                "linux-x64" => "libcef.so",
                "osx-arm64" => $"{Framework}.framework/{Framework}",
                _ => throw new PlatformNotSupportedException(NativeMethods.Rid),
            };
            return Path.GetFullPath(Path.Combine(installationRoot, relativePath));
        }

        internal static string MacFrameworkRoot(string executablePath, bool helper)
        {
            string parent = Path.GetDirectoryName(Path.GetFullPath(executablePath))!;
            return Path.GetFullPath(Path.Combine(parent, helper ? "../../.." : "../Frameworks"));
        }

        internal static string Load(string installationRoot)
        {
            string path = LibraryPath(installationRoot);
            lock (Gate)
            {
                string actualRid = GetProcessRid();
                if (actualRid != NativeMethods.Rid)
                {
                    throw LoadFailure(path, $"ABI mismatch. Process RID is {actualRid}.");
                }

                if (loadedPath != null)
                {
                    var comparison = actualRid == "win-x64" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    return string.Equals(loadedPath, path, comparison) ? loadedPath :
                        throw LoadFailure(path, $"CEF is already loaded from '{loadedPath}'.");
                }

                nint candidate = 0;
                try
                {
                    candidate = Open(path, actualRid);
                    nint RequireExport(string name)
                    {
                        nint address = FindExport(candidate, name, actualRid);
                        return address != 0 ? address : throw LoadFailure(path, $"Missing export '{name}'.");
                    }
                    var apiHash = (delegate* unmanaged[Cdecl]<int, int, nint>)RequireExport("cef_api_hash");
                    var apiVersion = (delegate* unmanaged[Cdecl]<int>)RequireExport("cef_api_version");
                    string? platformHash = Marshal.PtrToStringAnsi(apiHash(NativeMethods.ApiVersion, 0));
                    int selectedVersion = apiVersion();
                    string? commit = Marshal.PtrToStringAnsi(apiHash(NativeMethods.ApiVersion, 2));
                    if (selectedVersion != NativeMethods.ApiVersion ||
                        platformHash != NativeMethods.ApiHash || commit != NativeMethods.CefCommit)
                    {
                        throw LoadFailure(path, $"Actual API {selectedVersion}, hash '{platformHash}', commit '{commit}'.");
                    }

                    var symbols = new Dictionary<string, nint>(StringComparer.Ordinal);
                    foreach (string name in NativeMethods.RequiredExports)
                    {
                        symbols.Add(name, RequireExport(name));
                    }
                    exports = symbols;
                    handle = candidate;
                    loadedPath = path;
                    return path;
                }
                catch (Exception error) when (error is Win32Exception || error is DllNotFoundException || error is BadImageFormatException)
                {
                    throw LoadFailure(path, $"OS rejected the library or a dependency. {error.Message}", error);
                }
                finally
                {
                    if (candidate != 0 && loadedPath == null)
                    {
                        Close(candidate, actualRid);
                    }
                }
            }
        }

        internal static nint Export(string name)
        {
            lock (Gate)
            {
                return (exports ?? throw new InvalidOperationException("Load CEF before calling its API."))[name];
            }
        }

        private static string GetProcessRid()
        {
#if NET8_0_OR_GREATER
            var architecture = RuntimeInformation.ProcessArchitecture;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && architecture == Architecture.X64)
            {
                return "win-x64";
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && architecture == Architecture.X64)
            {
                return "linux-x64";
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) && architecture == Architecture.Arm64)
            {
                return "osx-arm64";
            }
            return RuntimeInformation.RuntimeIdentifier;
#else
            return Environment.OSVersion.Platform == PlatformID.Win32NT && Environment.Is64BitProcess
                ? "win-x64" : $"{Environment.OSVersion.Platform}/{IntPtr.Size * 8}";
#endif
        }

        private static Exception LoadFailure(string path, string reason, Exception? inner = null) =>
            new InvalidOperationException(
                $"CEF load failed. RID {NativeMethods.Rid}, path '{path}', required CEF {NativeMethods.CefVersion}, " +
                $"API {NativeMethods.ApiVersion}, hash '{NativeMethods.ApiHash}'. {reason}", inner);

        private static nint Open(string path, string rid)
        {
            if (rid == "win-x64")
            {
                const uint searchDllLoadDir = 0x100;
                const uint searchDefaultDirs = 0x1000;
                nint result = LoadLibraryEx(path, 0, searchDllLoadDir | searchDefaultDirs);
                return result != 0 ? result : throw new Win32Exception(Marshal.GetLastWin32Error());
            }

#if NET8_0_OR_GREATER
            if (rid == "osx-arm64")
            {
                const int lazyLocalFirst = 0x1 | 0x4 | 0x100;
                nint result = dlopen(path, lazyLocalFirst);
                return result != 0 ? result : throw new DllNotFoundException(Marshal.PtrToStringUTF8(dlerror()));
            }
            return NativeLibrary.Load(path);
#else
            throw new PlatformNotSupportedException(rid);
#endif
        }

        private static nint FindExport(nint module, string name, string rid)
        {
            if (rid == "win-x64")
            {
                return GetProcAddress(module, name);
            }
#if NET8_0_OR_GREATER
            return NativeLibrary.TryGetExport(module, name, out nint address) ? address : 0;
#else
            throw new PlatformNotSupportedException(rid);
#endif
        }

        private static void Close(nint module, string rid)
        {
            if (rid == "win-x64")
            {
                FreeLibrary(module);
            }
#if NET8_0_OR_GREATER
            else
            {
                NativeLibrary.Free(module);
            }
#endif
        }

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint LoadLibraryEx(string path, nint file, uint flags);

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern nint GetProcAddress(nint module, string name);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern int FreeLibrary(nint module);

#if NET8_0_OR_GREATER
        [DllImport("/usr/lib/libSystem.B.dylib", ExactSpelling = true)]
        private static extern nint dlopen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("/usr/lib/libSystem.B.dylib", ExactSpelling = true)]
        private static extern nint dlerror();
#endif
    }
}
