using Backend.Cef.Interop;
using System;

namespace Backend.Cef
{
    /// <summary>Describes a native CEF library loaded by the P/Invoke backend.</summary>
    public sealed class CefRuntime
    {
        private CefRuntime(string libraryPath, Version version, int apiVersion, string apiHash)
        {
            LibraryPath = libraryPath;
            Version = version;
            ApiVersion = apiVersion;
            ApiHash = apiHash;
        }

        /// <summary>Gets the absolute path to the loaded CEF library.</summary>
        public string LibraryPath { get; }

        /// <summary>Gets the major, minor and patch version reported by the loaded library.</summary>
        public Version Version { get; }

        /// <summary>Gets the CEF C API version targeted by the interop bindings.</summary>
        public int ApiVersion { get; }

        /// <summary>Gets the platform-specific CEF API hash verified during loading.</summary>
        public string ApiHash { get; }

        /// <summary>Loads the native CEF library and verifies its C API compatibility.</summary>
        /// <param name="installationDirectory">The directory that contains the CEF installation.</param>
        /// <returns>The version and path of the loaded library.</returns>
        /// <exception cref="ArgumentException">The installation directory is null, empty or whitespace.</exception>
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

        /// <summary>Copies a string through CEF's native UTF-16 string representation.</summary>
        /// <param name="value">The text to copy.</param>
        /// <returns>The text copied back into managed memory.</returns>
        /// <exception cref="ArgumentNullException">The input string is null.</exception>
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
