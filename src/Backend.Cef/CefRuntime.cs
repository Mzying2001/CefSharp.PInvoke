using Backend.Cef.Interop;
using System;

namespace Backend.Cef
{
    public sealed class CefRuntime
    {
        private CefRuntime(string libraryPath, Version version, int apiVersion, string apiHash)
        {
            LibraryPath = libraryPath;
            Version = version;
            ApiVersion = apiVersion;
            ApiHash = apiHash;
        }

        public string LibraryPath { get; }

        public Version Version { get; }

        public int ApiVersion { get; }

        public string ApiHash { get; }

        public static CefRuntime Load(string installationDirectory)
        {
            if (string.IsNullOrWhiteSpace(installationDirectory))
            {
                throw new ArgumentException("Specify an installation directory containing the CEF library.",
                    nameof(installationDirectory));
            }
            string path = CefLibrary.Load(installationDirectory);
            var version = new Version(NativeMethods.cef_version_info(0), NativeMethods.cef_version_info(1),
                NativeMethods.cef_version_info(2));
            return new CefRuntime(path, version, NativeMethods.ApiVersion, NativeMethods.ApiHash);
        }

        public unsafe string CopyString(string value)
        {
            if (value == null)
            {
                throw new ArgumentNullException(nameof(value));
            }
            cef_string_utf16_t copy = default;
            try
            {
                CefStrings.CopyTo(value, &copy);
                return CefStrings.Read(&copy);
            }
            finally
            {
                NativeMethods.cef_string_utf16_clear((nint)(&copy));
            }
        }
    }
}
