using Backend.Cef.Interop;
using System;
using System.IO;
using System.Security.Cryptography;

namespace Backend.Platform
{
    internal static class CefDeployment
    {
        internal static void CheckMacBundle(string root)
        {
            string role = Path.GetFileName(Environment.ProcessPath) + " Helper (Renderer)";
            Check(Path.Combine(root, "Chromium Embedded Framework.framework", "Resources"),
                Path.Combine(root, role + ".app", "Contents", "MacOS", role));
        }

        internal static unsafe void ConfigurePaths(cef_settings_t* settings, string root, string? helper,
            string? resources = null, string? locales = null)
        {
            if (OperatingSystem.IsMacOS())
            {
                CefStrings.CopyTo(Path.GetFullPath(Path.Combine(root, "../..")), &settings->main_bundle_path);
                CefStrings.CopyTo(Path.Combine(root, "Chromium Embedded Framework.framework"), &settings->framework_dir_path);
                return;
            }
            if (helper != null) { CefStrings.CopyTo(helper, &settings->browser_subprocess_path); }
            CefStrings.CopyTo(Resolve(resources, ""), &settings->resources_dir_path);
            CefStrings.CopyTo(Resolve(locales, "locales"), &settings->locales_dir_path);

            string Resolve(string? value, string fallback) =>
                Path.GetFullPath(Path.Combine(root, string.IsNullOrWhiteSpace(value) ? fallback : value));
        }

        // All three locked distributions use the same icudtl.dat (see versions.lock.json).
        private const string IcuHash = "e1ed8f674bb8449731b79cae956042da59f9ecbd37c8d3f86586a22b4836e5b2";

        internal static void Check(string root, string helper)
        {
            if (!File.Exists(helper))
            {
                throw new FileNotFoundException($"The {NativeMethods.Rid} CEF subprocess apphost is missing: '{helper}'.", helper);
            }

            // Check once in the browser process, before CEF can abort in native ICU initialization.
            string path = Path.Combine(root, "icudtl.dat");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"The {NativeMethods.Rid} CEF ICU data is missing: '{path}'.", path);
            }
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            if (actual != IcuHash)
            {
                throw new InvalidDataException($"Invalid {NativeMethods.Rid} CEF resource '{path}'. Expected SHA256 {IcuHash}, got {actual}.");
            }
        }
    }
}
